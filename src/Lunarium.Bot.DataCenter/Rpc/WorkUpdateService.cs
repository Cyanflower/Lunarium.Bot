using System.Net;

using Discord.WebSocket;
using Lunarium.Bot.DataCenter.Database;
using Lunarium.Bot.DataCenter.DataProcess;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Utils;
using Lunarium.Bot.Proto.DataCenter;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.Rpc;

/// <summary>作品更新 RPC 业务处理结果。</summary>
internal sealed record WorkUpdateOutcome(HttpStatusCode StatusCode, WorkUpdatedResponse Response);

/// <summary>外部作品更新通知业务服务接口（便于 RPC 单元测试替换）。</summary>
internal interface IWorkUpdateService
{
    Task<WorkUpdateOutcome> RecordWorkUpdatedAsync(
        WorkUpdatedRequest request,
        string normalizedSequenceId,
        CancellationToken cancellationToken);
}

/// <summary>
/// 外部作品 Bot 上报作品更新的业务执行体。
/// <para>
/// 支持代理楼主：不校验 <c>request.AuthorId == posts_main.author_id</c>，保持 <c>posts_main.author_id</c> 不变，
/// 仅将更新次数与更新积分计入 <c>request.AuthorId</c>，并记录审计日志。
/// </para>
/// </summary>
internal sealed class WorkUpdateService : IWorkUpdateService
{
    private const string DbIncidentKey = "rpc-work-updated-db";

    private readonly ILogger _logger;
    private readonly ILogger _auditLogger;
    private readonly DatabaseService _databaseService;
    private readonly DiscordSocketClient _discordSocketClient;
    private readonly AsyncRetryPolicy _dbRetryPolicy;
    private readonly IDataCenterHealthReporter _healthReporter;
    private readonly PendingWorkUpdateMessageTracker _pendingWorkUpdateMessages;

    public WorkUpdateService(
        ILogger logger,
        DatabaseService databaseService,
        DiscordSocketClient discordSocketClient,
        [FromKeyedServices("DbPolicy")] AsyncRetryPolicy dbRetryPolicy,
        IDataCenterHealthReporter? healthReporter = null,
        PendingWorkUpdateMessageTracker? pendingWorkUpdateMessages = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(databaseService);
        ArgumentNullException.ThrowIfNull(discordSocketClient);
        ArgumentNullException.ThrowIfNull(dbRetryPolicy);

        _logger = logger.ForContext("Rpc.WorkUpdate");
        _auditLogger = logger.ForContext("Audit");
        _databaseService = databaseService;
        _discordSocketClient = discordSocketClient;
        _dbRetryPolicy = dbRetryPolicy;
        _healthReporter = healthReporter ?? NullDataCenterHealthReporter.Instance;
        _pendingWorkUpdateMessages = pendingWorkUpdateMessages ?? new PendingWorkUpdateMessageTracker();
    }

    /// <summary>
    /// 计算实际写入数据库的更新时间、跳转链接与是否代理楼主。
    /// 若传入时间（或兜底时间）与库中现有 <c>updated_at</c> 完全相等，递增 1 微秒以确保 PG 触发器 T.5/T.6 触发。
    /// </summary>
    internal static (DateTimeOffset EffectiveUpdatedAt, string EffectiveJumpUrl, bool IsProxyOwner)
        ResolveEffectiveUpdateFields(
            DatabaseService.PostWorkUpdateTarget post,
            WorkUpdatedRequest request,
            DateTimeOffset nowUtc)
    {
        var baseUpdatedAt = (request.UpdatedAt ?? nowUtc).ToUniversalTime();
        var effectiveUpdatedAt = post.UpdatedAt is { } existing && existing.ToUniversalTime() == baseUpdatedAt
            ? baseUpdatedAt + TimeSpan.FromMicroseconds(1)
            : baseUpdatedAt;

        string effectiveJumpUrl;
        if (!string.IsNullOrWhiteSpace(request.UpdatedJumpUrl))
        {
            effectiveJumpUrl = request.UpdatedJumpUrl.Trim();
        }
        else if (request.MessageId is > 0)
        {
            effectiveJumpUrl = $"https://discord.com/channels/{post.GuildId}/{post.ThreadId}/{request.MessageId.Value}";
        }
        else if (!string.IsNullOrWhiteSpace(post.UpdatedJumpUrl))
        {
            effectiveJumpUrl = post.UpdatedJumpUrl;
        }
        else
        {
            effectiveJumpUrl = post.JumpUrl;
        }

        var isProxyOwner = request.AuthorId != post.AuthorId;
        return (effectiveUpdatedAt, effectiveJumpUrl, isProxyOwner);
    }

    public async Task<WorkUpdateOutcome> RecordWorkUpdatedAsync(
        WorkUpdatedRequest request,
        string normalizedSequenceId,
        CancellationToken cancellationToken)
    {
        var pendingMessageId = request.MessageId is > 0 ? request.MessageId.Value : 0;
        var registeredPending = false;

        try
        {
            var result = await _dbRetryPolicy.ExecuteAsync(async () =>
            {
                await using var connection = _databaseService.GetConnection();
                await connection.OpenAsync(cancellationToken);
                await using var transaction = (NpgsqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

                var post = await _databaseService.GetPostForWorkUpdateAsync(transaction, request.ThreadId);
                if (post is null)
                {
                    return (
                        Found: false,
                        Deleted: false,
                        Post: (DatabaseService.PostWorkUpdateTarget?)null,
                        EffectiveUpdatedAt: default(DateTimeOffset),
                        EffectiveJumpUrl: string.Empty,
                        NewUpdateCount: 0,
                        IsProxyOwner: false,
                        MarkedMessage: 0);
                }

                if (post.IsDeleted)
                {
                    return (
                        Found: true,
                        Deleted: true,
                        Post: post,
                        EffectiveUpdatedAt: default(DateTimeOffset),
                        EffectiveJumpUrl: string.Empty,
                        NewUpdateCount: 0,
                        IsProxyOwner: false,
                        MarkedMessage: 0);
                }

                var (effectiveUpdatedAt, effectiveJumpUrl, isProxyOwner) =
                    ResolveEffectiveUpdateFields(post, request, DateTimeOffset.UtcNow);

                var newUpdateCount = await _databaseService.RecordPostWorkUpdateAsync(
                    transaction,
                    request.ThreadId,
                    effectiveJumpUrl,
                    effectiveUpdatedAt);

                if (newUpdateCount is null)
                {
                    return (
                        Found: true,
                        Deleted: true,
                        Post: post,
                        EffectiveUpdatedAt: default(DateTimeOffset),
                        EffectiveJumpUrl: string.Empty,
                        NewUpdateCount: 0,
                        IsProxyOwner: false,
                        MarkedMessage: 0);
                }

                var userData = new UserData
                {
                    UserId = request.AuthorId,
                    UserUsername = ResolveUsername(request.AuthorId),
                    UserThreadCountDelta = 0,
                    UserMessageCountDelta = 0,
                    UserUpdateCountDelta = 1,
                    UserCreditLv1Delta = Credit.ForUpdate(CreditLevel.Level1, post.ChannelId),
                    UserCreditLv2Delta = Credit.ForUpdate(CreditLevel.Level2, post.ChannelId),
                    UserCreditLv3Delta = Credit.ForUpdate(CreditLevel.Level3, post.ChannelId),
                };
                await _databaseService.UpsertUserStatusDataAsync(transaction, userData);

                var markedMessage = 0;
                if (pendingMessageId > 0)
                {
                    // 先登记待标记再执行 UPDATE，消除与 Discord Gateway 消息入库的竞态窗口。
                    _pendingWorkUpdateMessages.MarkPending(pendingMessageId);
                    registeredPending = true;
                    markedMessage = await _databaseService.MarkMessageAsWorkUpdateAsync(
                        transaction,
                        pendingMessageId);
                }

                await transaction.CommitAsync(cancellationToken);

                if (pendingMessageId > 0 && markedMessage > 0)
                {
                    _pendingWorkUpdateMessages.Complete(pendingMessageId);
                    registeredPending = false;
                }

                return (
                    Found: true,
                    Deleted: false,
                    Post: post,
                    EffectiveUpdatedAt: effectiveUpdatedAt,
                    EffectiveJumpUrl: effectiveJumpUrl,
                    NewUpdateCount: newUpdateCount.Value,
                    IsProxyOwner: isProxyOwner,
                    MarkedMessage: markedMessage);
            });

            _healthReporter.ResolveIncidentIfActive(
                "Database",
                DbIncidentKey,
                "DataCenter 外部作品更新数据库写入已恢复正常");

            if (!result.Found)
            {
                if (registeredPending && pendingMessageId > 0)
                {
                    _pendingWorkUpdateMessages.Complete(pendingMessageId);
                }

                return new WorkUpdateOutcome(
                    HttpStatusCode.NotFound,
                    new WorkUpdatedResponse { Message = $"未找到帖子 {request.ThreadId}" });
            }

            if (result.Deleted || result.Post is null)
            {
                if (registeredPending && pendingMessageId > 0)
                {
                    _pendingWorkUpdateMessages.Complete(pendingMessageId);
                }

                return new WorkUpdateOutcome(
                    HttpStatusCode.NotFound,
                    new WorkUpdatedResponse { Message = $"帖子 {request.ThreadId} 已删除" });
            }

            if (result.IsProxyOwner)
            {
                _logger.Info(
                    "检测到代理楼主作品更新: SequenceId={SequenceId}, ThreadId={ThreadId}, PostAuthorId={PostAuthorId}, UpdateAuthorId={UpdateAuthorId}",
                    normalizedSequenceId,
                    request.ThreadId,
                    result.Post.AuthorId,
                    request.AuthorId);
            }

            _auditLogger.Info(
                "RPC 作品更新已记录: SequenceId={SequenceId}, ThreadId={ThreadId}, AuthorId={AuthorId}, PostAuthorId={PostAuthorId}, IsProxyOwner={IsProxyOwner}, UpdateCount={UpdateCount}, MessageId={MessageId}, MarkedMessage={MarkedMessage}, UpdatedAt={UpdatedAt}, UpdatedJumpUrl={UpdatedJumpUrl}",
                normalizedSequenceId,
                request.ThreadId,
                request.AuthorId,
                result.Post.AuthorId,
                result.IsProxyOwner,
                result.NewUpdateCount,
                request.MessageId,
                result.MarkedMessage,
                result.EffectiveUpdatedAt,
                result.EffectiveJumpUrl);

            return new WorkUpdateOutcome(
                HttpStatusCode.OK,
                new WorkUpdatedResponse
                {
                    Updated = true,
                    ThreadId = request.ThreadId,
                    AuthorId = request.AuthorId,
                    SequenceId = normalizedSequenceId,
                    UpdateCount = result.NewUpdateCount,
                    UpdatedAt = result.EffectiveUpdatedAt,
                    UpdatedJumpUrl = result.EffectiveJumpUrl,
                });
        }
        catch (Exception ex)
        {
            if (registeredPending && pendingMessageId > 0)
            {
                _pendingWorkUpdateMessages.Complete(pendingMessageId);
            }

            if (DataProcessService.IsDatabaseException(ex))
            {
                _healthReporter.ReportIncident(
                    "Database",
                    IncidentSeverity.Error,
                    "DataCenter 外部作品更新写入数据库失败",
                    $"{ex.GetType().Name}: {ex.Message}",
                    DbIncidentKey);
            }

            throw;
        }
    }

    private string ResolveUsername(ulong userId)
    {
        var user = _discordSocketClient.GetUser(userId);
        return user?.GlobalName ?? user?.Username ?? "Unknown User";
    }
}
