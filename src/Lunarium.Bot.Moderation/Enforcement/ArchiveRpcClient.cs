using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Archive;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>调用本机 <c>Lunarium.Bot.Archive</c> RPC 的客户端抽象（便于单测与联调）。</summary>
public interface IArchiveRpcClient
{
    Task<RpcCallResult<PriorityArchiveAddResponse>> AddPriorityArchiveAsync(
        PriorityArchiveAddRequest request,
        CancellationToken cancellationToken = default);

    Task<RpcCallResult<SimpleArchiveResponse>> RemovePriorityArchiveAsync(
        PriorityArchiveRemoveRequest request,
        CancellationToken cancellationToken = default);

    Task<RpcCallResult<ThreadLockResponse>> LockThreadAsync(
        ThreadLockRequest request,
        CancellationToken cancellationToken = default);

    Task<RpcCallResult<ThreadUnlockResponse>> UnlockThreadAsync(
        ThreadUnlockRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>基于 <see cref="LocalHttpClient"/> 的本机 Archive RPC 客户端实现。</summary>
public sealed class LocalArchiveRpcClient : IArchiveRpcClient, IDisposable
{
    private readonly LocalHttpClient _httpClient;

    public LocalArchiveRpcClient(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader)
        : this(logger, ResolveArchiveTarget(configLoader.Value.RpcConfig))
    {
    }

    private LocalArchiveRpcClient(ILogger logger, RemoteRpcTargetConfig target)
        : this(
            logger,
            target.BuildBaseAddress(),
            target.ResolveAuthToken(
                logger.ForContext("Enforcement.LocalArchiveRpcClient"),
                fallbackEnvVar: "ARCHIVE_RPC_TOKEN"),
            TimeSpan.FromSeconds(target.TimeoutSeconds))
    {
    }

    public LocalArchiveRpcClient(
        ILogger logger,
        Uri baseAddress,
        string? authToken,
        TimeSpan? timeout = null)
    {
        _httpClient = new LocalHttpClient(
            logger.ForContext("Enforcement.LocalArchiveRpcClient"),
            new LocalHttpClientOptions
            {
                BaseAddress = baseAddress,
                AuthToken = authToken,
                Timeout = timeout ?? TimeSpan.FromSeconds(30),
            });
    }

    private static RemoteRpcTargetConfig ResolveArchiveTarget(RpcConfig rpcConfig)
    {
        if (!rpcConfig.TryGetRemote(ModerationConfig.ArchiveRpcServiceName, out var target))
        {
            throw new InvalidOperationException(
                $"RpcConfig.Remote 中缺少目标服务 '{ModerationConfig.ArchiveRpcServiceName}'。");
        }

        return target;
    }

    public Task<RpcCallResult<PriorityArchiveAddResponse>> AddPriorityArchiveAsync(
        PriorityArchiveAddRequest request,
        CancellationToken cancellationToken = default) =>
        _httpClient.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            request,
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse,
            cancellationToken);

    public Task<RpcCallResult<SimpleArchiveResponse>> RemovePriorityArchiveAsync(
        PriorityArchiveRemoveRequest request,
        CancellationToken cancellationToken = default) =>
        _httpClient.PostAsync(
            ArchiveProtoRoutes.PriorityRemove,
            request,
            ArchiveProtoJson.Context.PriorityArchiveRemoveRequest,
            ArchiveProtoJson.Context.SimpleArchiveResponse,
            cancellationToken);

    public Task<RpcCallResult<ThreadLockResponse>> LockThreadAsync(
        ThreadLockRequest request,
        CancellationToken cancellationToken = default) =>
        _httpClient.PostAsync(
            ArchiveProtoRoutes.ThreadLock,
            request,
            ArchiveProtoJson.Context.ThreadLockRequest,
            ArchiveProtoJson.Context.ThreadLockResponse,
            cancellationToken);

    public Task<RpcCallResult<ThreadUnlockResponse>> UnlockThreadAsync(
        ThreadUnlockRequest request,
        CancellationToken cancellationToken = default) =>
        _httpClient.PostAsync(
            ArchiveProtoRoutes.ThreadUnlock,
            request,
            ArchiveProtoJson.Context.ThreadUnlockRequest,
            ArchiveProtoJson.Context.ThreadUnlockResponse,
            cancellationToken);

    public void Dispose() => _httpClient.Dispose();
}
