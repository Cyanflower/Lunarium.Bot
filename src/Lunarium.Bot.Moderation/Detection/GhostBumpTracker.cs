using System.Net;
using Discord;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Logging;
using Polly.Retry;

namespace Lunarium.Bot.Moderation.Detection;

/// <summary>
/// 判定删除动作是作者自删还是管理员删帖的抽象（便于单元测试隔离 Discord Audit Log）。
/// </summary>
public interface IGhostDeleteAuditor
{
    Task<DeleteActorKind> ResolveDeleteActorAsync(
        ulong guildId,
        ulong threadId,
        ulong authorId,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken);
}

/// <summary>
/// 基于 Discord Audit Log（<see cref="ActionType.MessageDeleted"/>）的删帖来源判定器。
/// <para>
/// 若 Bot 缺少 <c>ViewAuditLog</c> 权限（403）或发生异常，自动降级返回 <see cref="DeleteActorKind.Unknown"/>，
/// 绝不抛出阻断幽灵顶帖检测。
/// </para>
/// </summary>
public sealed class DiscordAuditLogDeleteAuditor : IGhostDeleteAuditor
{
    private static readonly TimeSpan AuditLogSettleDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan AuditLogMatchWindow = TimeSpan.FromSeconds(45);

    private readonly ILogger _logger;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimiter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;

    public DiscordAuditLogDeleteAuditor(
        ILogger logger,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimiter)
    {
        _logger = logger.ForContext("Detection.DiscordAuditLogDeleteAuditor");
        _client = client;
        _rateLimiter = rateLimiter;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    public async Task<DeleteActorKind> ResolveDeleteActorAsync(
        ulong guildId,
        ulong threadId,
        ulong authorId,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken)
    {
        var guild = _client.GetGuild(guildId);
        if (guild is null)
        {
            return DeleteActorKind.Unknown;
        }

        // Discord Audit Log 对 MessageDeleted 写入有轻微延迟，稍等 1.5s 再查以减少误判。
        await Task.Delay(AuditLogSettleDelay, cancellationToken);

        try
        {
            var entries = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync<List<RestAuditLogEntry>>(
                    async _ => (await guild.GetAuditLogsAsync(limit: 10, actionType: ActionType.MessageDeleted).FlattenAsync()).ToList(),
                    token),
                cancellationToken);

            foreach (var entry in entries)
            {
                if (entry.Data is not MessageDeleteAuditLogData data)
                {
                    continue;
                }

                if (data.ChannelId != threadId || data.Target?.Id != authorId)
                {
                    continue;
                }

                // Audit Log 聚合更新可能复用稍早条目，检查创建时间接近删除时间。
                if (Math.Abs((deletedAt - entry.CreatedAt).TotalSeconds) <= AuditLogMatchWindow.TotalSeconds
                    && entry.User?.Id != authorId)
                {
                    return DeleteActorKind.Moderator;
                }
            }

            return DeleteActorKind.Self;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.Warning("缺少 ViewAuditLog 权限，无法区分自删与管理删帖，已降级为 Unknown: GuildId={GuildId}", guildId);
            return DeleteActorKind.Unknown;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "查询删帖 Audit Log 失败，已降级为 Unknown: GuildId={GuildId}, ThreadId={ThreadId}",
                guildId, threadId);
            return DeleteActorKind.Unknown;
        }
    }
}

/// <summary>
/// OP 幽灵顶帖追踪器：捕获 30 分钟内删除的 OP 消息，排除管理员删帖后进入 10 分钟观察期，
/// 到期未补发实质更新则确认记次并交由 <see cref="RuleDetectionEngine"/> 评估。
/// </summary>
public sealed class GhostBumpTracker
{
    private readonly ILogger _logger;
    private readonly ForumMessageCache _cache;
    private readonly RuleDetectionEngine _ruleEngine;
    private readonly IGhostDeleteAuditor _auditor;

    public GhostBumpTracker(
        ILogger logger,
        ForumMessageCache cache,
        RuleDetectionEngine ruleEngine,
        IGhostDeleteAuditor auditor)
    {
        _logger = logger.ForContext("Detection.GhostBumpTracker");
        _cache = cache;
        _ruleEngine = ruleEngine;
        _auditor = auditor;
    }

    /// <summary>处理一条监控论坛帖内的消息删除事件。</summary>
    public async Task HandleMessageDeletedAsync(
        ulong guildId,
        ulong messageId,
        DateTimeOffset deletedAt,
        RuleThresholds thresholds,
        CancellationToken cancellationToken)
    {
        var cached = _cache.GetMessage(guildId, messageId);
        if (cached is null)
        {
            return;
        }

        // 首楼消息或管理/豁免身份组发言不参与幽灵顶帖，但仍标记已删除以保持 AI 调查上下文准确。
        if (cached.MessageId == cached.ThreadId || cached.IsExemptAuthor)
        {
            _cache.MarkDeleted(guildId, messageId, deletedAt, DeleteActorKind.Unknown);
            return;
        }

        var meta = _cache.GetThreadMeta(guildId, cached.ThreadId);
        var isOp = meta is not null && meta.OwnerId != 0 && meta.OwnerId == cached.AuthorId;
        var age = deletedAt - cached.CreatedAt;
        var maxAge = TimeSpan.FromMinutes(thresholds.GhostDeleteMaxAgeMinutes);
        var isShortLivedLowInfo = age >= TimeSpan.Zero
                                  && age <= TimeSpan.FromSeconds(10)
                                  && cached.IsEffectiveLowInfo
                                  && !cached.IsReplyToOther;

        if (!isOp || age < TimeSpan.Zero || age > maxAge)
        {
            // 非 OP 的短命低信息量删除同样查询 Audit Log，供预审识别“秒删脚本”时区分自删与管理员删帖。
            var shortLivedActor = isShortLivedLowInfo
                ? await _auditor.ResolveDeleteActorAsync(
                    guildId,
                    cached.ThreadId,
                    cached.AuthorId,
                    deletedAt,
                    cancellationToken)
                : DeleteActorKind.Unknown;
            _cache.MarkDeleted(guildId, messageId, deletedAt, shortLivedActor);
            return;
        }

        var actorKind = await _auditor.ResolveDeleteActorAsync(
            guildId,
            cached.ThreadId,
            cached.AuthorId,
            deletedAt,
            cancellationToken);

        _cache.MarkDeleted(guildId, messageId, deletedAt, actorKind);

        if (actorKind == DeleteActorKind.Moderator)
        {
            _logger.Info(
                "检测到管理员删除 OP 消息，不计幽灵顶帖: GuildId={GuildId}, ThreadId={ThreadId}, MessageId={MessageId}",
                guildId, cached.ThreadId, messageId);
            return;
        }

        var check = new PendingGhostCheck
        {
            MessageId = cached.MessageId,
            GuildId = guildId,
            ForumChannelId = cached.ForumChannelId,
            ThreadId = cached.ThreadId,
            AuthorId = cached.AuthorId,
            AuthorDisplayName = cached.AuthorDisplayName,
            CreatedAt = cached.CreatedAt,
            DeletedAt = deletedAt,
            LifeSeconds = Math.Max(0, (int)Math.Round(age.TotalSeconds)),
            Deadline = deletedAt + TimeSpan.FromMinutes(thresholds.GhostFollowupWaitMinutes),
            ContentSnapshot = cached.Content,
            MediaSummary = cached.MediaSummary,
            DeleteActorKind = actorKind,
        };

        _cache.AddPendingGhostCheck(check);
        _logger.Info(
            "登记幽灵顶帖观察: GuildId={GuildId}, ThreadId={ThreadId}, AuthorId={AuthorId}, LifeSec={LifeSec}, Actor={Actor}, Deadline={Deadline}",
            guildId, cached.ThreadId, cached.AuthorId, check.LifeSeconds, actorKind, check.Deadline);
    }

    /// <summary>扫描所有已到 10 分钟截止时间且未补发实质更新的幽灵顶帖候选，返回新命中的触发列表。</summary>
    public IReadOnlyList<DetectionTrigger> ProcessDueChecks(
        DateTimeOffset now,
        Func<ulong, RuleThresholds?> thresholdsResolver)
    {
        var dueChecks = _cache.TakeDueGhostChecks(now);
        if (dueChecks.Count == 0)
        {
            return [];
        }

        var triggers = new List<DetectionTrigger>();

        foreach (var check in dueChecks)
        {
            var thresholds = thresholdsResolver(check.GuildId);
            if (thresholds is null)
            {
                continue;
            }

            var confirmed = new ConfirmedGhostBump
            {
                MessageId = check.MessageId,
                GuildId = check.GuildId,
                ThreadId = check.ThreadId,
                AuthorId = check.AuthorId,
                AuthorDisplayName = check.AuthorDisplayName,
                CreatedAt = check.CreatedAt,
                DeletedAt = check.DeletedAt,
                ConfirmedAt = now,
                LifeSeconds = check.LifeSeconds,
                ContentSnapshot = check.ContentSnapshot,
                MediaSummary = check.MediaSummary,
                DeleteActorKind = check.DeleteActorKind,
            };

            _cache.AddConfirmedGhostBump(confirmed);

            var trigger = _ruleEngine.EvaluateGhostBumpConfirmed(confirmed, thresholds);
            if (trigger is not null)
            {
                triggers.Add(trigger);
            }
        }

        return triggers;
    }
}
