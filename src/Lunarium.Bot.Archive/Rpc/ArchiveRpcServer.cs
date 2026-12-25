using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.Health;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Proto.Archive;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.Archive.Rpc;

/// <summary>内部 RPC 健康检查响应。</summary>
public sealed class ArchiveHealthResponse
{
    /// <summary>固定为 <c>ok</c>。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>服务端当前 UTC 时间。</summary>
    public DateTimeOffset Timestamp { get; init; }
}

/// <summary>健康检查响应的源生成 JSON 上下文。</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ArchiveHealthResponse))]
internal partial class ArchiveHealthJsonContext : JsonSerializerContext
{
}

/// <summary>健康检查的统一 JSON 序列化设置与上下文。</summary>
internal static class ArchiveHealthJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly ArchiveHealthJsonContext Context = new(Options);
}

/// <summary>
/// <c>Lunarium.Bot.Archive</c> 的内部 HTTP RPC 服务端（仅监听 <c>127.0.0.1</c>）。
/// <para>
/// 与斜杠命令共用 <see cref="ArchiveOperationService"/>，同一 <c>SequenceId</c> 在 10 分钟内幂等。
/// 监听配置位于 <c>RpcConfig.Local</c>，鉴权 Token 按 <c>AuthTokenFile → AuthTokenEnvVar / ARCHIVE_RPC_TOKEN</c> 顺序解析；
/// 未设置时按 <see cref="LocalHttpServer"/> 约定打 Warning 并放行。
/// </para>
/// </summary>
public sealed class ArchiveRpcServer : IAsyncDisposable
{
    /// <summary>单次 RPC 处理的最长时间（幂等共享执行体使用）。</summary>
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromMinutes(3);

    private readonly ILogger _logger;
    private readonly IArchiveOperations _operationService;
    private readonly IArchiveHealthReporter _healthReporter;
    private readonly bool _enabled;
    private readonly int _port;
    private readonly LocalHttpServer? _server;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly IdempotencyGate<PriorityArchiveAddResponse> _priorityAddGate = new(TimeSpan.FromMinutes(10));
    private readonly IdempotencyGate<SimpleArchiveResponse> _priorityRemoveGate = new(TimeSpan.FromMinutes(10));
    private readonly IdempotencyGate<ThreadLockResponse> _threadLockGate = new(TimeSpan.FromMinutes(10));
    private readonly IdempotencyGate<ThreadUnlockResponse> _threadUnlockGate = new(TimeSpan.FromMinutes(10));

    private int _started;
    private int _disposed;

    internal ArchiveRpcServer(
        ILogger logger,
        ConfigLoader<ArchiveConfig> configLoader,
        IArchiveOperations operationService,
        IArchiveHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("Rpc.Archive");
        _operationService = operationService;
        _healthReporter = healthReporter ?? NullArchiveHealthReporter.Instance;

        var localRpc = configLoader.Value.RpcConfig?.Local;
        _enabled = localRpc?.Enabled == true;
        _port = localRpc?.Port ?? ArchiveConfig.DefaultRpcPort;

        if (!_enabled || localRpc is null)
        {
            return;
        }

        // 优先从 RpcConfig.Local.AuthTokenFile 读取，缺失时回落 AuthTokenEnvVar 或默认环境变量 ARCHIVE_RPC_TOKEN。
        // 均未设置时传 null，LocalHttpServer.Start() 会按同一约定打 Warning 并跳过鉴权。
        var token = localRpc.ResolveAuthToken(_logger, fallbackEnvVar: "ARCHIVE_RPC_TOKEN");

        _server = new LocalHttpServer(_logger, new LocalHttpServerOptions
        {
            Port = _port,
            AuthToken = token,
        });

        _server.MapPost(
            ArchiveProtoRoutes.PriorityAdd,
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse,
            HandlePriorityAddAsync);

        _server.MapPost(
            ArchiveProtoRoutes.PriorityRemove,
            ArchiveProtoJson.Context.PriorityArchiveRemoveRequest,
            ArchiveProtoJson.Context.SimpleArchiveResponse,
            HandlePriorityRemoveAsync);

        _server.MapPost(
            ArchiveProtoRoutes.ThreadLock,
            ArchiveProtoJson.Context.ThreadLockRequest,
            ArchiveProtoJson.Context.ThreadLockResponse,
            HandleThreadLockAsync);

        _server.MapPost(
            ArchiveProtoRoutes.ThreadUnlock,
            ArchiveProtoJson.Context.ThreadUnlockRequest,
            ArchiveProtoJson.Context.ThreadUnlockResponse,
            HandleThreadUnlockAsync);

        _server.MapGet(
            "/healthz",
            ArchiveHealthJson.Context.ArchiveHealthResponse,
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
            // 排空超时后仍有共享执行体在跑：确保它们能在进程退出前被取消。
            // 已 Dispose 时重复进入这里不再抛异常，保持 StopAsync 幂等。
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

    #region Handler

    private async Task<RpcResult<PriorityArchiveAddResponse>> HandlePriorityAddAsync(
        PriorityArchiveAddRequest request,
        CancellationToken cancellationToken)
    {
        var sequenceId = NormalizeSequenceId(request.SequenceId);
        if (sequenceId is null)
        {
            return RpcResult<PriorityArchiveAddResponse>.Status(
                HttpStatusCode.BadRequest,
                new PriorityArchiveAddResponse { Message = "SequenceId 不能为空且长度不能超过 128" });
        }

        using var track = _logger.BeginTrack(sequenceId);

        try
        {
            var result = await _priorityAddGate.ExecuteAsync(
                sequenceId,
                token => ExecutePriorityAddAsync(request, token),
                callerToken: cancellationToken,
                executionToken: _shutdownCts.Token);

            track.Info(
                "RPC 优先归档完成: GuildId={GuildId}, ThreadId={ThreadId}, Status={Status}, IsUpdated={IsUpdated}",
                request.GuildId, request.ThreadId, result.StatusCode, result.Body.IsUpdated);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            track.Warning("RPC 优先归档等待被调用方取消: GuildId={GuildId}, ThreadId={ThreadId}",
                request.GuildId, request.ThreadId);
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "RPC 优先归档失败: GuildId={GuildId}, ThreadId={ThreadId}",
                request.GuildId, request.ThreadId);
            ReportRpcError(ArchiveProtoRoutes.PriorityAdd, ex);
            return RpcResult<PriorityArchiveAddResponse>.Status(
                HttpStatusCode.InternalServerError,
                new PriorityArchiveAddResponse { Message = "服务内部错误" });
        }
    }

    private async Task<RpcResult<SimpleArchiveResponse>> HandlePriorityRemoveAsync(
        PriorityArchiveRemoveRequest request,
        CancellationToken cancellationToken)
    {
        var sequenceId = NormalizeSequenceId(request.SequenceId);
        if (sequenceId is null)
        {
            return RpcResult<SimpleArchiveResponse>.Status(
                HttpStatusCode.BadRequest,
                new SimpleArchiveResponse { Message = "SequenceId 不能为空且长度不能超过 128" });
        }

        using var track = _logger.BeginTrack(sequenceId);

        try
        {
            var result = await _priorityRemoveGate.ExecuteAsync(
                sequenceId,
                token => ExecutePriorityRemoveAsync(request, token),
                callerToken: cancellationToken,
                executionToken: _shutdownCts.Token);

            track.Info(
                "RPC 优先归档移除完成: GuildId={GuildId}, ThreadId={ThreadId}, Status={Status}",
                request.GuildId, request.ThreadId, result.StatusCode);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            track.Warning("RPC 优先归档移除等待被调用方取消: GuildId={GuildId}, ThreadId={ThreadId}",
                request.GuildId, request.ThreadId);
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "RPC 优先归档移除失败: GuildId={GuildId}, ThreadId={ThreadId}",
                request.GuildId, request.ThreadId);
            ReportRpcError(ArchiveProtoRoutes.PriorityRemove, ex);
            return RpcResult<SimpleArchiveResponse>.Status(
                HttpStatusCode.InternalServerError,
                new SimpleArchiveResponse { Message = "服务内部错误" });
        }
    }

    private async Task<RpcResult<ThreadLockResponse>> HandleThreadLockAsync(
        ThreadLockRequest request,
        CancellationToken cancellationToken)
    {
        var sequenceId = NormalizeSequenceId(request.SequenceId);
        if (sequenceId is null)
        {
            return RpcResult<ThreadLockResponse>.Status(
                HttpStatusCode.BadRequest,
                new ThreadLockResponse { Message = "SequenceId 不能为空且长度不能超过 128" });
        }

        using var track = _logger.BeginTrack(sequenceId);

        try
        {
            var result = await _threadLockGate.ExecuteAsync(
                sequenceId,
                token => ExecuteThreadLockAsync(request, token),
                callerToken: cancellationToken,
                executionToken: _shutdownCts.Token);

            track.Info(
                "RPC 锁帖完成: GuildId={GuildId}, ThreadId={ThreadId}, Status={Status}, IsUpdated={IsUpdated}",
                request.GuildId, request.ThreadId, result.StatusCode, result.Body.IsUpdated);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            track.Warning("RPC 锁帖等待被调用方取消: GuildId={GuildId}, ThreadId={ThreadId}",
                request.GuildId, request.ThreadId);
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "RPC 锁帖失败: GuildId={GuildId}, ThreadId={ThreadId}",
                request.GuildId, request.ThreadId);
            ReportRpcError(ArchiveProtoRoutes.ThreadLock, ex);
            return RpcResult<ThreadLockResponse>.Status(
                HttpStatusCode.InternalServerError,
                new ThreadLockResponse { Message = "服务内部错误" });
        }
    }

    private async Task<RpcResult<ThreadUnlockResponse>> HandleThreadUnlockAsync(
        ThreadUnlockRequest request,
        CancellationToken cancellationToken)
    {
        var sequenceId = NormalizeSequenceId(request.SequenceId);
        if (sequenceId is null)
        {
            return RpcResult<ThreadUnlockResponse>.Status(
                HttpStatusCode.BadRequest,
                new ThreadUnlockResponse { Message = "SequenceId 不能为空且长度不能超过 128" });
        }

        using var track = _logger.BeginTrack(sequenceId);

        try
        {
            var result = await _threadUnlockGate.ExecuteAsync(
                sequenceId,
                token => ExecuteThreadUnlockAsync(request, token),
                callerToken: cancellationToken,
                executionToken: _shutdownCts.Token);

            track.Info(
                "RPC 解锁完成: GuildId={GuildId}, ThreadId={ThreadId}, Status={Status}, WasLocked={WasLocked}",
                request.GuildId, request.ThreadId, result.StatusCode, result.Body.WasLocked);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            track.Warning("RPC 解锁等待被调用方取消: GuildId={GuildId}, ThreadId={ThreadId}",
                request.GuildId, request.ThreadId);
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "RPC 解锁失败: GuildId={GuildId}, ThreadId={ThreadId}",
                request.GuildId, request.ThreadId);
            ReportRpcError(ArchiveProtoRoutes.ThreadUnlock, ex);
            return RpcResult<ThreadUnlockResponse>.Status(
                HttpStatusCode.InternalServerError,
                new ThreadUnlockResponse { Message = "服务内部错误" });
        }
    }

    private Task<RpcResult<ArchiveHealthResponse>> HandleHealthAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(RpcResult<ArchiveHealthResponse>.Ok(new ArchiveHealthResponse
        {
            Status = "ok",
            Timestamp = DateTimeOffset.UtcNow,
        }));
    }

    #endregion

    #region 执行体

    private Task<RpcResult<PriorityArchiveAddResponse>> ExecutePriorityAddAsync(
        PriorityArchiveAddRequest request,
        CancellationToken shutdownToken)
    {
        return RunWithExecutionTimeoutAsync(
            ArchiveProtoRoutes.PriorityAdd,
            async token =>
            {
                var result = await _operationService.AddPriorityAsync(
                    request.GuildId,
                    request.ThreadId,
                    request.OperatorId,
                    request.Reason,
                    request.ExpireAt,
                    request.ArchiveImmediately,
                    request.OnlyExtendExpiration,
                    token);

                if (result.StatusCode == HttpStatusCode.OK)
                {
                    return RpcResult<PriorityArchiveAddResponse>.Ok(new PriorityArchiveAddResponse
                    {
                        IsUpdated = result.IsUpdated,
                        EffectiveExpireAt = result.EffectiveEntry?.ExpireAt,
                    });
                }

                if (result.StatusCode == HttpStatusCode.InternalServerError)
                {
                    ReportRpcError(ArchiveProtoRoutes.PriorityAdd, result.Message);
                }

                return RpcResult<PriorityArchiveAddResponse>.Status(
                    result.StatusCode,
                    new PriorityArchiveAddResponse { Message = result.Message });
            },
            message => new PriorityArchiveAddResponse { Message = message },
            shutdownToken);
    }

    private Task<RpcResult<SimpleArchiveResponse>> ExecutePriorityRemoveAsync(
        PriorityArchiveRemoveRequest request,
        CancellationToken shutdownToken)
    {
        return RunWithExecutionTimeoutAsync(
            ArchiveProtoRoutes.PriorityRemove,
            async token =>
            {
                var result = await _operationService.RemovePriorityAsync(
                    request.GuildId,
                    request.ThreadId,
                    request.OperatorId,
                    token);

                if (result.StatusCode == HttpStatusCode.OK)
                {
                    return RpcResult<SimpleArchiveResponse>.Ok(new SimpleArchiveResponse());
                }

                if (result.StatusCode == HttpStatusCode.InternalServerError)
                {
                    ReportRpcError(ArchiveProtoRoutes.PriorityRemove, result.Message);
                }

                return RpcResult<SimpleArchiveResponse>.Status(
                    result.StatusCode,
                    new SimpleArchiveResponse { Message = result.Message });
            },
            message => new SimpleArchiveResponse { Message = message },
            shutdownToken);
    }

    private Task<RpcResult<ThreadLockResponse>> ExecuteThreadLockAsync(
        ThreadLockRequest request,
        CancellationToken shutdownToken)
    {
        return RunWithExecutionTimeoutAsync(
            ArchiveProtoRoutes.ThreadLock,
            async token =>
            {
                var result = await _operationService.LockThreadAsync(
                    request.GuildId,
                    request.ThreadId,
                    request.OperatorId,
                    request.Reason,
                    request.ExpireAt,
                    request.OnlyExtendExpiration,
                    token);

                if (result.StatusCode == HttpStatusCode.OK)
                {
                    return RpcResult<ThreadLockResponse>.Ok(new ThreadLockResponse
                    {
                        IsUpdated = result.IsUpdated,
                        EffectiveExpireAt = result.EffectiveEntry?.ExpireAt,
                    });
                }

                if (result.StatusCode == HttpStatusCode.InternalServerError)
                {
                    ReportRpcError(ArchiveProtoRoutes.ThreadLock, result.Message);
                }

                return RpcResult<ThreadLockResponse>.Status(
                    result.StatusCode,
                    new ThreadLockResponse { Message = result.Message });
            },
            message => new ThreadLockResponse { Message = message },
            shutdownToken);
    }

    private Task<RpcResult<ThreadUnlockResponse>> ExecuteThreadUnlockAsync(
        ThreadUnlockRequest request,
        CancellationToken shutdownToken)
    {
        return RunWithExecutionTimeoutAsync(
            ArchiveProtoRoutes.ThreadUnlock,
            async token =>
            {
                var result = await _operationService.UnlockThreadAsync(
                    request.GuildId,
                    request.ThreadId,
                    request.OperatorId,
                    request.KeepArchived,
                    token);

                if (result.StatusCode == HttpStatusCode.OK)
                {
                    return RpcResult<ThreadUnlockResponse>.Ok(new ThreadUnlockResponse
                    {
                        WasLocked = result.WasLocked,
                    });
                }

                if (result.StatusCode == HttpStatusCode.InternalServerError)
                {
                    ReportRpcError(ArchiveProtoRoutes.ThreadUnlock, result.Message);
                }

                return RpcResult<ThreadUnlockResponse>.Status(
                    result.StatusCode,
                    new ThreadUnlockResponse { Message = result.Message });
            },
            message => new ThreadUnlockResponse { Message = message },
            shutdownToken);
    }

    #endregion

    private async Task<RpcResult<TResponse>> RunWithExecutionTimeoutAsync<TResponse>(
        string route,
        Func<CancellationToken, Task<RpcResult<TResponse>>> action,
        Func<string, TResponse> errorFactory,
        CancellationToken shutdownToken)
    {
        // 仅在单飞共享执行体内部创建并释放超时 CTS，避免与长生命周期 _shutdownCts 绑定后泄漏。
        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        execCts.CancelAfter(ExecutionTimeout);

        try
        {
            return await action(execCts.Token);
        }
        catch (OperationCanceledException) when (!shutdownToken.IsCancellationRequested && execCts.IsCancellationRequested)
        {
            _logger.Warning("RPC 执行超过 {TimeoutSeconds}s 上限，已超时返回: Route={Route}", ExecutionTimeout.TotalSeconds, route);
            _healthReporter.ReportIncident(
                "Rpc",
                IncidentSeverity.Error,
                $"内部 RPC 执行超时: {route}",
                $"处理超过 {ExecutionTimeout.TotalSeconds:F0}s 上限",
                $"rpc-timeout:{route}");
            return RpcResult<TResponse>.Status(
                HttpStatusCode.GatewayTimeout,
                errorFactory("请求处理超时"));
        }
    }

    private void ReportRpcError(string route, Exception ex)
        => ReportRpcError(route, $"{ex.GetType().Name}: {ex.Message}");

    private void ReportRpcError(string route, string? detail)
    {
        _healthReporter.ReportIncident(
            "Rpc",
            IncidentSeverity.Error,
            $"内部 RPC 处理异常: {route}",
            detail,
            $"rpc-error:{route}");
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
