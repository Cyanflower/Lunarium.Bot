using System.Net;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using HealthConfig = Lunarium.Bot.Framework.Health.HealthConfig;

namespace Lunarium.Bot.HealthMonitor.Ingress;

/// <summary>
/// <c>Lunarium.Bot.HealthMonitor</c> 的本机环回 HTTP 接入服务端（复用 <see cref="LocalHttpServer"/>）。
/// 映射 <see cref="HealthProtoRoutes"/> 的全部 6 个 <c>POST</c> 端点并转发至 <see cref="BotRegistryService"/>。
/// </summary>
public sealed class HealthIngressServer : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly BotRegistryService _registry;
    private readonly bool _enabled;
    private readonly int _port;
    private readonly LocalHttpServer? _server;

    private int _started;
    private int _disposed;

    public HealthIngressServer(
        ILogger logger,
        ConfigLoader<HealthMonitorConfig> configLoader,
        BotRegistryService registry)
        : this(
            logger,
            configLoader?.Value.RpcConfig?.Local,
            registry)
    {
    }

    internal HealthIngressServer(
        ILogger logger,
        LocalRpcServerConfig? localRpc,
        BotRegistryService registry)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(registry);

        _logger = logger.ForContext("HealthIngress");
        _registry = registry;
        _enabled = localRpc?.Enabled == true;
        _port = localRpc?.Port ?? HealthMonitorConfig.DefaultRpcPort;

        if (!_enabled || localRpc is null)
        {
            return;
        }

        var authToken = localRpc.ResolveAuthToken(_logger, fallbackEnvVar: HealthConfig.DefaultAuthTokenEnvVar);
        _server = new LocalHttpServer(_logger, new LocalHttpServerOptions
        {
            Port = _port,
            AuthToken = authToken,
        });

        _server.MapPost(
            HealthProtoRoutes.Register,
            HealthProtoJson.Context.BotRegisterRequest,
            HealthProtoJson.Context.BotRegisterResponse,
            HandleRegisterAsync);

        _server.MapPost(
            HealthProtoRoutes.Heartbeat,
            HealthProtoJson.Context.HeartbeatRequest,
            HealthProtoJson.Context.HealthAckResponse,
            HandleHeartbeatAsync);

        _server.MapPost(
            HealthProtoRoutes.JobStart,
            HealthProtoJson.Context.JobStartRequest,
            HealthProtoJson.Context.HealthAckResponse,
            HandleJobStartAsync);

        _server.MapPost(
            HealthProtoRoutes.JobFinish,
            HealthProtoJson.Context.JobFinishRequest,
            HealthProtoJson.Context.HealthAckResponse,
            HandleJobFinishAsync);

        _server.MapPost(
            HealthProtoRoutes.Incident,
            HealthProtoJson.Context.IncidentReportRequest,
            HealthProtoJson.Context.HealthAckResponse,
            HandleIncidentAsync);

        _server.MapPost(
            HealthProtoRoutes.Panel,
            HealthProtoJson.Context.PanelReportRequest,
            HealthProtoJson.Context.HealthAckResponse,
            HandlePanelAsync);

        _server.MapPost(
            HealthProtoRoutes.Shutdown,
            HealthProtoJson.Context.BotShutdownRequest,
            HealthProtoJson.Context.HealthAckResponse,
            HandleShutdownAsync);
    }

    public bool IsEnabled => _enabled;

    public int Port => _port;

    public void Start()
    {
        if (!_enabled || _server is null)
        {
            _logger.Warning("RpcConfig.Local 未启用，跳过启动健康上报 HTTP 服务端");
            return;
        }

        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return;
        }

        _server.Start();
        _logger.Info("健康上报 HTTP 服务端已启动: http://127.0.0.1:{Port}/", _port);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_server is null)
        {
            return;
        }

        await _server.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_server is not null)
        {
            await _server.DisposeAsync();
        }
    }

    private async Task<RpcResult<BotRegisterResponse>> HandleRegisterAsync(
        BotRegisterRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.BotId)
            || string.IsNullOrWhiteSpace(request.BinName)
            || string.IsNullOrWhiteSpace(request.StartupId)
            || request.Pid <= 0)
        {
            return RpcResult<BotRegisterResponse>.Status(
                HttpStatusCode.BadRequest,
                new BotRegisterResponse
                {
                    Success = false,
                    Warning = "BotId、BinName、StartupId 不能为空且 Pid 必须大于 0。",
                });
        }

        var response = await _registry.HandleRegisterAsync(request, cancellationToken);
        return RpcResult<BotRegisterResponse>.Ok(response);
    }

    private async Task<RpcResult<HealthAckResponse>> HandleHeartbeatAsync(
        HeartbeatRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RunId) || string.IsNullOrWhiteSpace(request.ConnectionState))
        {
            return BadRequestAck("RunId 与 ConnectionState 不能为空。");
        }

        var response = await _registry.HandleHeartbeatAsync(request, cancellationToken);
        return RpcResult<HealthAckResponse>.Ok(response);
    }

    private async Task<RpcResult<HealthAckResponse>> HandleJobStartAsync(
        JobStartRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RunId)
            || string.IsNullOrWhiteSpace(request.JobId)
            || string.IsNullOrWhiteSpace(request.ExecId))
        {
            return BadRequestAck("RunId、JobId 与 ExecId 不能为空。");
        }

        var response = await _registry.HandleJobStartAsync(request, cancellationToken);
        return RpcResult<HealthAckResponse>.Ok(response);
    }

    private async Task<RpcResult<HealthAckResponse>> HandleJobFinishAsync(
        JobFinishRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RunId)
            || string.IsNullOrWhiteSpace(request.JobId)
            || string.IsNullOrWhiteSpace(request.ExecId))
        {
            return BadRequestAck("RunId、JobId 与 ExecId 不能为空。");
        }

        var response = await _registry.HandleJobFinishAsync(request, cancellationToken);
        return RpcResult<HealthAckResponse>.Ok(response);
    }

    private async Task<RpcResult<HealthAckResponse>> HandleIncidentAsync(
        IncidentReportRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RunId)
            || string.IsNullOrWhiteSpace(request.Category)
            || string.IsNullOrWhiteSpace(request.Title))
        {
            return BadRequestAck("RunId、Category 与 Title 不能为空。");
        }

        var response = await _registry.HandleIncidentAsync(request, cancellationToken);
        return RpcResult<HealthAckResponse>.Ok(response);
    }

    private async Task<RpcResult<HealthAckResponse>> HandlePanelAsync(
        PanelReportRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RunId)
            || string.IsNullOrWhiteSpace(request.PanelId)
            || string.IsNullOrWhiteSpace(request.Title))
        {
            return BadRequestAck("RunId、PanelId 与 Title 不能为空。");
        }

        var response = await _registry.HandlePanelAsync(request, cancellationToken);
        return RpcResult<HealthAckResponse>.Ok(response);
    }

    private async Task<RpcResult<HealthAckResponse>> HandleShutdownAsync(
        BotShutdownRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RunId))
        {
            return BadRequestAck("RunId 不能为空。");
        }

        var response = await _registry.HandleShutdownAsync(request, cancellationToken);
        return RpcResult<HealthAckResponse>.Ok(response);
    }

    private static RpcResult<HealthAckResponse> BadRequestAck(string message) =>
        RpcResult<HealthAckResponse>.Status(
            HttpStatusCode.BadRequest,
            new HealthAckResponse
            {
                Accepted = false,
                Message = message,
            });
}
