using System.Text.Json;
using Lunarium.Bot.AI;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Triage;

/// <summary>
/// 为单次预审任务构造 4 个纯缓存只读工具（零 Discord REST 消耗）。
/// </summary>
internal static class ModerationTriageTools
{
    public static IReadOnlyList<AiToolDefinition> BuildForGuild(
        ulong guildId,
        ulong suspectUserId,
        int cleanResetDays,
        ForumMessageCache cache,
        ViolationLedgerService ledger)
    {
        return
        [
            AiToolDefinition.Create(
                name: "get_thread_context",
                description: "查询缓存中指定帖子（线程）的近期前后文消息，含时间、作者角色([OP]/[嫌疑人]/[管理/豁免]/[他人])、附件摘要与删帖存活秒数。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetThreadContextArgs,
                handler: (args, _) =>
                {
                    var limit = Math.Clamp(args.Limit ?? 25, 1, 40);
                    var meta = cache.GetThreadMeta(guildId, args.ThreadId);
                    var ownerId = meta?.OwnerId ?? 0;
                    var messages = cache.GetThreadContextAround(guildId, args.ThreadId, args.AroundMessageId, limit);

                    var result = new GetThreadContextResult(
                        ThreadId: args.ThreadId,
                        ForumName: meta?.ForumName,
                        Title: meta?.Title,
                        OwnerId: ownerId,
                        MessageCount: messages.Count,
                        Messages: messages.Select(m => ToToolMessage(m, ownerId, suspectUserId)).ToList());

                    return Task.FromResult(JsonSerializer.Serialize(result, ModerationJsonContext.Relaxed.GetThreadContextResult));
                }),

            AiToolDefinition.Create(
                name: "get_user_recent_messages",
                description: "查询缓存中某用户近 N 小时（默认 24，最大 24）在监控论坛内的全部发言与删帖记录，可按 thread_id 过滤。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetUserRecentMessagesArgs,
                handler: (args, _) =>
                {
                    var hours = Math.Clamp(args.WindowHours ?? 24, 1, 24);
                    var limit = Math.Clamp(args.Limit ?? 40, 1, 60);
                    var since = DateTimeOffset.UtcNow - TimeSpan.FromHours(hours);
                    var messages = cache.GetUserRecentMessages(guildId, args.UserId, since, args.ThreadId, limit);
                    var ghosts = cache.GetRecentGhostBumps(guildId, args.UserId, DateTimeOffset.UtcNow.AddHours(-24));

                    var items = messages.Select(m =>
                    {
                        var ownerId = cache.GetThreadMeta(guildId, m.ThreadId)?.OwnerId ?? 0;
                        return ToToolMessage(m, ownerId, suspectUserId);
                    }).ToList();

                    var result = new GetUserRecentMessagesResult(
                        UserId: args.UserId,
                        WindowHours: hours,
                        TotalMessages: items.Count,
                        DistinctThreads: items.Select(i => i.ThreadId).Distinct().Count(),
                        ConfirmedGhostBumps24h: ghosts.Count,
                        Messages: items);

                    return Task.FromResult(JsonSerializer.Serialize(result, ModerationJsonContext.Relaxed.GetUserRecentMessagesResult));
                }),

            AiToolDefinition.Create(
                name: "get_thread_meta",
                description: "查询缓存中指定帖子的元信息（所属论坛分区名、帖子标题、OP 用户 ID、创建时间）。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetThreadMetaArgs,
                handler: (args, _) =>
                {
                    var meta = cache.GetThreadMeta(guildId, args.ThreadId);
                    var result = meta is null
                        ? new GetThreadMetaResult(false, args.ThreadId, 0, null, null, 0, null)
                        : new GetThreadMetaResult(
                            true,
                            meta.ThreadId,
                            meta.ForumChannelId,
                            meta.ForumName,
                            meta.Title,
                            meta.OwnerId,
                            meta.CreatedAt.ToString("O"));

                    return Task.FromResult(JsonSerializer.Serialize(result, ModerationJsonContext.Relaxed.GetThreadMetaResult));
                }),

            AiToolDefinition.Create(
                name: "get_user_violation_history",
                description: "查询本风控系统账本中该用户的当前有效违规次数（含 7 天清零状态）、推荐档位与近期历史处罚记录。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetUserViolationHistoryArgs,
                handler: (args, _) =>
                {
                    var status = ledger.GetUserStatus(guildId, args.UserId, cleanResetDays, DateTimeOffset.UtcNow);
                    var records = status.RecentRecords
                        .Select(r => new ToolViolationRecordItem(
                            RecordId: ViolationRecord.FormatId(r.RecordId),
                            ExecutedAtUtc: r.ExecutedAt.ToString("O"),
                            EffectiveTier: r.EffectiveTier,
                            Rule: r.PrimaryRule.DescribeForStaff(),
                            IsOpViolation: r.IsOpViolation,
                            Reason: r.Reason,
                            IsRevoked: r.IsRevoked))
                        .ToList();

                    var result = new GetUserViolationHistoryResult(
                        UserId: args.UserId,
                        ActiveStreakCount: status.ActiveStreakCount,
                        RecommendedTier: status.RecommendedTier,
                        LastEffectiveTier: status.LastEffectiveTier,
                        ResetsAtUtc: status.ResetsAt?.ToString("O"),
                        RecentRecords: records);

                    return Task.FromResult(JsonSerializer.Serialize(result, ModerationJsonContext.Relaxed.GetUserViolationHistoryResult));
                }),
        ];
    }

    private static ToolMessageItem ToToolMessage(CachedForumMessage msg, ulong ownerId, ulong suspectUserId)
    {
        var tags = new List<string>(3);
        if (ownerId != 0 && msg.AuthorId == ownerId)
        {
            tags.Add("OP");
        }

        if (msg.AuthorId == suspectUserId)
        {
            tags.Add("嫌疑人");
        }

        if (msg.IsExemptAuthor)
        {
            tags.Add("管理/豁免");
        }

        var roleTag = tags.Count == 0 ? "他人" : string.Join('/', tags);
        int? lifeSec = msg.DeletedAt is { } delAt
            ? Math.Max(0, (int)Math.Round((delAt - msg.CreatedAt).TotalSeconds))
            : null;

        return new ToolMessageItem(
            MessageId: msg.MessageId,
            ThreadId: msg.ThreadId,
            AuthorId: msg.AuthorId,
            RoleTag: roleTag,
            CreatedAtUtc: msg.CreatedAt.ToString("O"),
            Content: msg.Content.Length > 200 ? msg.Content[..200] + "…" : msg.Content,
            VisibleChars: msg.VisibleCharCount,
            HasSubstantiveMedia: msg.HasSubstantiveMedia,
            MediaSummary: msg.MediaSummary,
            IsReplyToOther: msg.IsReplyToOther,
            IsEffectiveLowInfo: msg.IsEffectiveLowInfo,
            IsDeleted: msg.DeletedAt is not null,
            LifeSeconds: lifeSec,
            DeleteActor: msg.DeletedAt is not null ? msg.DeleteActorKind.ToString() : null);
    }
}
