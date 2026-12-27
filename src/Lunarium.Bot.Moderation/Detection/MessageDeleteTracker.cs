using System.Net;
using Discord;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using Polly.Retry;

namespace Lunarium.Bot.Moderation.Detection;

/// <summary>
/// 判定删除动作是作者自删还是管理员删消息的抽象（便于单元测试隔离 Discord Audit Log）。
/// </summary>
public interface IMessageDeleteAuditor
{
    Task<DeleteActorKind> ResolveDeleteActorAsync(
        ulong guildId,
        ulong threadId,
        ulong authorId,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken);
}

/// <summary>
/// 基于 Discord Audit Log（<see cref="ActionType.MessageDeleted"/>）的删消息来源判定器。
/// <para>
/// 若 Bot 缺少 <c>ViewAuditLog</c> 权限（403）或发生异常，自动降级返回 <see cref="DeleteActorKind.Unknown"/>，
/// 绝不抛出阻断删消息标记或脚本识别。
/// </para>
/// </summary>
public sealed class DiscordAuditLogDeleteAuditor : IMessageDeleteAuditor
{
    private static readonly TimeSpan AuditLogSettleDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan AuditLogMatchWindow = TimeSpan.FromSeconds(45);

    private readonly ILogger _logger;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimiter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly IModerationHealthReporter _healthReporter;

    public DiscordAuditLogDeleteAuditor(
        ILogger logger,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimiter)
        : this(logger, client, rateLimiter, healthReporter: null)
    {
    }

    internal DiscordAuditLogDeleteAuditor(
        ILogger logger,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimiter,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Detection.DiscordAuditLogDeleteAuditor");
        _client = client;
        _rateLimiter = rateLimiter;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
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

            _healthReporter.ResolveIncidentIfActive(
                "Discord",
                $"audit-log-perm:{guildId}",
                "删消息 Audit Log 权限已恢复正常");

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
            _logger.Warning("缺少 ViewAuditLog 权限，无法区分自删与管理删消息，已降级为 Unknown: GuildId={GuildId}", guildId);
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Warning,
                "缺少 ViewAuditLog 权限，秒删脚本检测降级",
                $"GuildId={guildId} 返回 403，无法区分自删与管理删消息",
                $"audit-log-perm:{guildId}");
            return DeleteActorKind.Unknown;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "查询删消息 Audit Log 失败，已降级为 Unknown: GuildId={GuildId}, ThreadId={ThreadId}",
                guildId, threadId);
            return DeleteActorKind.Unknown;
        }
    }
}

/// <summary>
/// 消息删除追踪器：保留已删除消息在 24h 滑窗内的完整记录（删消息不影响频率/冷却/刷楼统计）；
/// 仅对存活 ≤ 10s 的低信息量非 Reply 删除补查 Audit Log，将删除来源与毫秒级时间写入缓存作后续卷宗佐证（路线 B：短删永不单独立案）。
/// </summary>
public sealed class MessageDeleteTracker
{
    private readonly ILogger _logger;
    private readonly ForumMessageCache _cache;
    private readonly IMessageDeleteAuditor _auditor;

    public MessageDeleteTracker(
        ILogger logger,
        ForumMessageCache cache,
        RuleDetectionEngine ruleEngine,
        IMessageDeleteAuditor auditor)
    {
        _ = ruleEngine;
        _logger = logger.ForContext("Detection.MessageDeleteTracker");
        _cache = cache;
        _auditor = auditor;
    }

    /// <summary>处理一条监控论坛帖内的消息删除事件；仅留痕与补查短删来源，永不单独触发立案。</summary>
    public async Task<DetectionTrigger?> HandleMessageDeletedAsync(
        ulong guildId,
        ulong messageId,
        DateTimeOffset deletedAt,
        RuleThresholds thresholds,
        CancellationToken cancellationToken)
    {
        _ = thresholds;
        var cached = _cache.GetMessage(guildId, messageId);
        if (cached is null)
        {
            return null;
        }

        var ageSeconds = (deletedAt - cached.CreatedAt).TotalSeconds;
        var shouldAuditDeleteActor = cached.MessageId != cached.ThreadId
                                     && !cached.IsExemptAuthor
                                     && !cached.IsReplyToOther
                                     && cached.IsEffectiveLowInfo
                                     && ageSeconds >= 0
                                     && ageSeconds <= ScriptPatternDetector.ShortDeleteMaxSeconds;

        if (!shouldAuditDeleteActor)
        {
            _cache.MarkDeleted(guildId, messageId, deletedAt, DeleteActorKind.Unknown);
            return null;
        }

        var actorKind = await _auditor.ResolveDeleteActorAsync(
            guildId,
            cached.ThreadId,
            cached.AuthorId,
            deletedAt,
            cancellationToken);

        var updated = _cache.MarkDeleted(guildId, messageId, deletedAt, actorKind);
        if (updated is not null)
        {
            _logger.Debug(
                "已记录短删来源供卷宗佐证: GuildId={GuildId}, UserId={UserId}, ThreadId={ThreadId}, MessageId={MessageId}, Actor={Actor}, LifeMs={LifeMs}",
                guildId,
                updated.AuthorId,
                updated.ThreadId,
                updated.MessageId,
                actorKind,
                (int)Math.Round(Math.Max(0, (deletedAt - updated.CreatedAt).TotalMilliseconds)));
        }

        // 路线 B：短删特征仅在已触发其他规则时作为卷宗佐证，绝不单独立案。
        return null;
    }
}
