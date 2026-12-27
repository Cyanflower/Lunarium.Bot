using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Proto.DataCenter;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.DataCenter.Rpc;

/// <summary>内部 RPC 健康检查响应。</summary>
public sealed class DataCenterHealthResponse
{
    /// <summary>固定为 <c>ok</c>。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>服务端当前 UTC 时间。</summary>
    public DateTimeOffset Timestamp { get; init; }
}

/// <summary>健康检查响应的源生成 JSON 上下文。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DataCenterHealthResponse))]
internal partial class DataCenterHealthJsonContext : JsonSerializerContext
{
}

/// <summary>健康检查的统一 JSON 序列化设置与上下文。</summary>
internal static class DataCenterHealthJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly DataCenterHealthJsonContext Context = new(Options);
}

/// <summary>
/// <c>Lunarium.Bot.DataCenter</c> 的内部 HTTP RPC 服务端（仅监听 <c>127.0.0.1</c>）。
/// <para>
/// 接收同机外部作品 Bot 的作品更新通知（<see cref="DataCenterProtoRoutes.WorkUpdated"/>），
/// 同一 <c>sequenceId</c> 在 10 分钟内幂等；非 <c>200</c> 响应与异常均不缓存。
/// </para>
/// </summary>
public sealed class DataCenterRpcServer : IAsyncDisposable
{
    /// <summary>单次 RPC 处理的最长时间（幂等共享执行体使用）。</summary>
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(30);

    private const string RpcIncidentKey = "rpc-work-updated";

    private readonly ILogger _logger;
    private readonly IWorkUpdateService _workUpdateService;
    private readonly IDataCenterHealthReporter _healthReporter;
    private readonly bool _enabled;
    private readonly int _port;
    private readonly LocalHttpServer? _server;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly IdempotencyGate<WorkUpdatedResponse> _workUpdatedGate = new(TimeSpan.FromMinutes(10));

    private int _started;
    private int _disposed;

    internal DataCenterRpcServer(
        ILogger logger,
        ConfigLoader<DataCenterConfig> configLoader,
        IWorkUpdateService workUpdateService,
        IDataCenterHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("Rpc.DataCenter");
        _workUpdateService = workUpdateService;
        _healthReporter = healthReporter ?? NullDataCenterHealthReporter.Instance;

        var localRpc = configLoader.Value.RpcConfig?.Local;
        _enabled = localRpc?.Enabled == true;
        _port = localRpc?.Port ?? DataCenterConfig.DefaultRpcPort;

        if (!_enabled || localRpc is null)
        {
            return;
        }

        // 优先从 RpcConfig.Local.AuthTokenFile 读取，缺失时回落 AuthTokenEnvVar 或 DATACENTER_RPC_TOKEN。
        // 均未设置时传 null，LocalHttpServer.Start() 会按约定打 Warning 并跳过鉴权。
        var token = localRpc.ResolveAuthToken(_logger, fallbackEnvVar: DataCenterConfig.DefaultRpcAuthTokenEnvVar);

        _server = new LocalHttpServer(_logger, new LocalHttpServerOptions
        {
            Port = _port,
            AuthToken = token,
            UseCamelCaseErrorBody = true,
        });

        _server.MapPost(
            DataCenterProtoRoutes.WorkUpdated,
            DataCenterProtoJson.Context.WorkUpdatedRequest,
            DataCenterProtoJson.Context.WorkUpdatedResponse,
            HandleWorkUpdatedAsync);

        _server.MapGet(
            "/healthz",
            DataCenterHealthJson.Context.DataCenterHealthResponse,
            HandleHealthAsync,
            requireAuth: false);
    }

    /// <summary>启动 RPC 监听；未启用或重复调用直接返回。</summary>
    public void Start()
    {
        if (_server is null)
        {
            _logger.Info("内部 RPC 服务端未启用（RpcConfig.Local.Enabled = false）");
            return;
        }

        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return;
        }

        try
        {
            _server.Start();
            _logger.Info("内部 RPC 服务端已启动: http://127.0.0.1:{Port}/", _port);
        }
        catch
        {
            Volatile.Write(ref _started, 0);
            throw;
        }
    }

    /// <summary>停止 RPC 并等待在途请求排空（重复调用安全）。</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_server is null)
        {
            return;
        }

        try
        {
            await _server.StopAsync(cancellationToken);
        }
        finally
        {
            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (_server is not null)
            {
                await _server.DisposeAsync();
            }
        }
        finally
        {
            _shutdownCts.Cancel();
            _shutdownCts.Dispose();
        }
    }

    private async Task<RpcResult<WorkUpdatedResponse>> HandleWorkUpdatedAsync(
        WorkUpdatedRequest request,
        CancellationToken cancellationToken)
    {
        var (normalizedRequest, sequenceId, validationError) = ValidateAndNormalizeRequest(request);
        if (validationError is not null || normalizedRequest is null || sequenceId is null)
        {
            return RpcResult<WorkUpdatedResponse>.Status(
                HttpStatusCode.BadRequest,
                new WorkUpdatedResponse { Message = validationError ?? "请求参数非法" });
        }

        using var track = _logger.BeginTrack(sequenceId);

        try
        {
            var result = await _workUpdatedGate.ExecuteAsync(
                sequenceId,
                token => ExecuteWorkUpdatedAsync(normalizedRequest, sequenceId, token),
                callerToken: cancellationToken,
                executionToken: _shutdownCts.Token);

            if (result.StatusCode == HttpStatusCode.OK)
            {
                _healthReporter.ResolveIncidentIfActive(
                    "Rpc",
                    RpcIncidentKey,
                    "DataCenter 内部 RPC 作品更新已恢复正常");
            }

            track.Info(
                "RPC 作品更新完成: ThreadId={ThreadId}, AuthorId={AuthorId}, Status={Status}, UpdateCount={UpdateCount}",
                normalizedRequest.ThreadId,
                normalizedRequest.AuthorId,
                result.StatusCode,
                result.Body.UpdateCount);

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            track.Warning(
                "RPC 作品更新等待被调用方取消: ThreadId={ThreadId}, AuthorId={AuthorId}",
                normalizedRequest.ThreadId,
                normalizedRequest.AuthorId);
            throw;
        }
        catch (Exception ex)
        {
            track.Error(
                ex,
                "RPC 作品更新失败: ThreadId={ThreadId}, AuthorId={AuthorId}",
                normalizedRequest.ThreadId,
                normalizedRequest.AuthorId);
            ReportRpcError($"{ex.GetType().Name}: {ex.Message}");
            return RpcResult<WorkUpdatedResponse>.Status(
                HttpStatusCode.InternalServerError,
                new WorkUpdatedResponse { Message = "服务内部错误" });
        }
    }

    private async Task<RpcResult<WorkUpdatedResponse>> ExecuteWorkUpdatedAsync(
        WorkUpdatedRequest request,
        string sequenceId,
        CancellationToken shutdownToken)
    {
        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        execCts.CancelAfter(ExecutionTimeout);

        try
        {
            var outcome = await _workUpdateService.RecordWorkUpdatedAsync(request, sequenceId, execCts.Token);

            if (outcome.StatusCode == HttpStatusCode.InternalServerError)
            {
                ReportRpcError(outcome.Response.Message);
            }

            return RpcResult<WorkUpdatedResponse>.Status(outcome.StatusCode, outcome.Response);
        }
        catch (OperationCanceledException) when (!shutdownToken.IsCancellationRequested && execCts.IsCancellationRequested)
        {
            _logger.Warning(
                "RPC 执行超过 {TimeoutSeconds}s 上限，已超时返回: Route={Route}, SequenceId={SequenceId}",
                ExecutionTimeout.TotalSeconds,
                DataCenterProtoRoutes.WorkUpdated,
                sequenceId);
            ReportRpcError($"处理超过 {ExecutionTimeout.TotalSeconds:F0}s 上限");
            return RpcResult<WorkUpdatedResponse>.Status(
                HttpStatusCode.GatewayTimeout,
                new WorkUpdatedResponse { Message = "请求处理超时" });
        }
    }

    private Task<RpcResult<DataCenterHealthResponse>> HandleHealthAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(RpcResult<DataCenterHealthResponse>.Ok(new DataCenterHealthResponse
        {
            Status = "ok",
            Timestamp = DateTimeOffset.UtcNow,
        }));
    }

    private void ReportRpcError(string? detail)
    {
        _healthReporter.ReportIncident(
            "Rpc",
            IncidentSeverity.Error,
            $"内部 RPC 处理异常: {DataCenterProtoRoutes.WorkUpdated}",
            detail,
            RpcIncidentKey);
    }

    private static (WorkUpdatedRequest? Normalized, string? SequenceId, string? Error) ValidateAndNormalizeRequest(
        WorkUpdatedRequest request)
    {
        var sequenceId = NormalizeSequenceId(request.SequenceId);
        if (sequenceId is null)
        {
            return (null, null, "sequenceId 不能为空且长度不能超过 128");
        }

        if (request.ThreadId == 0)
        {
            return (null, null, "threadId 必须大于 0");
        }

        if (request.AuthorId == 0)
        {
            return (null, null, "authorId 必须大于 0");
        }

        if (request.MessageId == 0)
        {
            return (null, null, "messageId 必须大于 0");
        }

        string? normalizedJumpUrl = null;
        if (!string.IsNullOrWhiteSpace(request.UpdatedJumpUrl))
        {
            var trimmedUrl = request.UpdatedJumpUrl.Trim();
            if (trimmedUrl.Length > 512)
            {
                return (null, null, "updatedJumpUrl 长度不能超过 512");
            }

            if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return (null, null, "updatedJumpUrl 必须是有效的 http/https 绝对链接");
            }

            normalizedJumpUrl = trimmedUrl;
        }

        var normalized = request with
        {
            SequenceId = sequenceId,
            UpdatedJumpUrl = normalizedJumpUrl,
        };

        return (normalized, sequenceId, null);
    }

    private static string? NormalizeSequenceId(string? sequenceId)
    {
        if (string.IsNullOrWhiteSpace(sequenceId))
        {
            return null;
        }

        var trimmed = sequenceId.Trim();
        return trimmed.Length > 128 ? null : trimmed;
    }
}
