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
    private const int StatisticsMessageLimit = 500;

    public static IReadOnlyList<AiToolDefinition> BuildForGuild(
        ulong guildId,
        ulong suspectUserId,
        int cleanResetDays,
        ForumMessageCache cache,
        ViolationLedgerService ledger,
        DateTimeOffset? referenceTime = null,
        DateTimeOffset? snapshotCutoff = null,
        int newThreadMaxAgeDays = 30,
        int burstMergeMinutes = 2)
    {
        var anchorTime = referenceTime ?? DateTimeOffset.UtcNow;

        return
        [
            AiToolDefinition.Create(
                name: "get_thread_context",
                description: "查询缓存中指定帖子（线程）的近期前后文消息，含时间、作者角色([OP]/[嫌疑人]/[管理/豁免]/[他人])、帖龄/新老帖标记、附件摘要与删消息存活秒数。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetThreadContextArgs,
                handler: (args, _) =>
                {
                    var limit = Math.Clamp(args.Limit ?? 25, 1, 40);
                    var meta = cache.GetThreadMeta(guildId, args.ThreadId);
                    var ownerId = meta?.OwnerId ?? 0;
                    var messages = cache.GetThreadContextAround(guildId, args.ThreadId, args.AroundMessageId, limit, snapshotCutoff);

                    var result = new GetThreadContextResult(
                        ThreadId: args.ThreadId,
                        ForumName: meta?.ForumName,
                        Title: meta?.Title,
                        OwnerId: ownerId,
                        MessageCount: messages.Count,
                        Messages: messages.Select(m => ToToolMessage(m, meta, suspectUserId, anchorTime, newThreadMaxAgeDays)).ToList());

                    return Task.FromResult(JsonSerializer.Serialize(result, ModerationJsonContext.Relaxed.GetThreadContextResult));
                }),

            AiToolDefinition.Create(
                name: "get_user_recent_messages",
                description: "查询缓存中某用户近 N 小时（默认 24，最大 24）在监控论坛内的全部发言与删消息记录（已删消息仍保留），并附带帖龄/新老帖标记与确定性统计：活动计数(ActivitySummary)、贴主归属集中度(OwnerBreakdown)、双向互顶信号(MutualBumpSignals)、等间隔周期节律(PeriodicIntervalSignals)与疑似脚本线索提示(ScriptSuspectSignals)。StatsTruncated=true 表示统计仅覆盖最近 500 条，可能不完整。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetUserRecentMessagesArgs,
                handler: (args, _) =>
                {
                    var hours = Math.Clamp(args.WindowHours ?? 24, 1, 24);
                    var limit = Math.Clamp(args.Limit ?? 40, 1, 60);
                    var since = anchorTime - TimeSpan.FromHours(hours);

                    // 统计分析基于完整窗口（缓存允许最多 500 条），避免因明细分页 limit 导致计数或互顶漏算
                    var allMessages = cache.GetUserRecentMessages(
                        guildId, args.UserId, since, args.ThreadId, limit: StatisticsMessageLimit, until: snapshotCutoff);
                    var statsTruncated = allMessages.Count >= StatisticsMessageLimit;

                    var metaCache = new Dictionary<ulong, CachedThreadMeta?>();
                    CachedThreadMeta? GetMeta(ulong tid)
                    {
                        if (!metaCache.TryGetValue(tid, out var found))
                        {
                            found = cache.GetThreadMeta(guildId, tid);
                            metaCache[tid] = found;
                        }

                        return found;
                    }

                    var summary = ComputeActivitySummary(allMessages, args.UserId, GetMeta);
                    var ownerBreakdown = ComputeOwnerBreakdown(allMessages, args.UserId, GetMeta);
                    var mutualSignals = args.ThreadId is null
                        ? ComputeMutualBumpSignals(
                            guildId,
                            args.UserId,
                            allMessages,
                            ownerBreakdown,
                            GetMeta,
                            cache,
                            since,
                            snapshotCutoff)
                        : [];
                    var periodicMatches = ScriptPatternDetector.ComputePeriodicIntervalMatches(allMessages, GetMeta, burstMergeMinutes);
                    var deleteMatches = ScriptPatternDetector.ComputeFixedDelayDeleteMatches(allMessages);
                    var cycleMatches = ScriptPatternDetector.ComputeFixedOrderCycleMatches(allMessages, burstMergeMinutes);
                    var periodicSignals = periodicMatches
                        .Select(p => new ToolPeriodicIntervalSignal(
                            ThreadId: p.ThreadId,
                            ThreadOwnerId: p.ThreadOwnerId,
                            MessageCount: p.MessageCount,
                            IntervalSeconds: p.IntervalSeconds,
                            SpreadSeconds: p.SpreadSeconds,
                            HighlyRegular: p.HighlyRegular))
                        .ToList();
                    var scriptSignals = ScriptPatternDetector.BuildToolScriptSignals(periodicMatches, deleteMatches, cycleMatches);

                    var tailStart = Math.Max(0, allMessages.Count - limit);
                    var pageItems = allMessages
                        .Skip(tailStart)
                        .Select(m => ToToolMessage(m, GetMeta(m.ThreadId), suspectUserId, anchorTime, newThreadMaxAgeDays))
                        .ToList();

                    var result = new GetUserRecentMessagesResult(
                        UserId: args.UserId,
                        WindowHours: hours,
                        TotalMessages: allMessages.Count,
                        DistinctThreads: allMessages.Select(m => m.ThreadId).Distinct().Count(),
                        StatsTruncated: statsTruncated,
                        ActivitySummary: summary,
                        OwnerBreakdown: ownerBreakdown,
                        MutualBumpSignals: mutualSignals,
                        PeriodicIntervalSignals: periodicSignals,
                        ScriptSuspectSignals: scriptSignals,
                        Messages: pageItems);

                    return Task.FromResult(JsonSerializer.Serialize(result, ModerationJsonContext.Relaxed.GetUserRecentMessagesResult));
                }),

            AiToolDefinition.Create(
                name: "get_thread_meta",
                description: "查询缓存中指定帖子的元信息（所属论坛分区名、CategoryId、帖子标题、OP 用户 ID、创建时间、帖龄与新老帖标记）。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetThreadMetaArgs,
                handler: (args, _) =>
                {
                    var meta = cache.GetThreadMeta(guildId, args.ThreadId);
                    if (meta is null)
                    {
                        return Task.FromResult(JsonSerializer.Serialize(
                            new GetThreadMetaResult(false, args.ThreadId, 0, 0, null, null, 0, null, 0, false),
                            ModerationJsonContext.Relaxed.GetThreadMetaResult));
                    }

                    var (ageDays, isNew) = ResolveThreadAge(meta, anchorTime, newThreadMaxAgeDays);
                    var effectiveCreated = meta.GetEffectiveCreatedAt();
                    var result = new GetThreadMetaResult(
                        true,
                        meta.ThreadId,
                        meta.ForumChannelId,
                        meta.CategoryId,
                        meta.ForumName,
                        meta.Title,
                        meta.OwnerId,
                        effectiveCreated == DateTimeOffset.MinValue ? null : effectiveCreated.ToString("O"),
                        ageDays ?? 0,
                        isNew ?? false);

                    return Task.FromResult(JsonSerializer.Serialize(result, ModerationJsonContext.Relaxed.GetThreadMetaResult));
                }),

            AiToolDefinition.Create(
                name: "get_user_violation_history",
                description: "查询本风控系统账本中该用户的当前有效违规次数（含 7 天清零状态）、推荐档位与近期历史处罚记录。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetUserViolationHistoryArgs,
                handler: (args, _) =>
                {
                    var status = ledger.GetUserStatus(guildId, args.UserId, cleanResetDays, anchorTime);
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

    internal static ToolActivitySummary ComputeActivitySummary(
        IReadOnlyList<CachedForumMessage> messages,
        ulong userId,
        Func<ulong, CachedThreadMeta?> getMeta)
    {
        var ownMsgs = 0;
        var ownLowNonReply = 0;
        var ownDel = 0;
        var otherMsgs = 0;
        var otherLowNonReply = 0;
        var otherDel = 0;
        var replyExempt = 0;
        var ownLifeSec = new List<double>();
        var otherLifeSec = new List<double>();

        foreach (var msg in messages)
        {
            if (msg.MessageId == msg.ThreadId)
            {
                continue;
            }

            var ownerId = getMeta(msg.ThreadId)?.OwnerId ?? 0;
            var isOwn = ownerId != 0 && ownerId == userId;

            if (msg.IsReplyToOther)
            {
                replyExempt++;
            }

            var isLowNonReply = msg.IsEffectiveLowInfo && !msg.IsReplyToOther && !msg.IsExemptAuthor;
            double? lifeSec = msg.DeletedAt is { } delAt
                ? Math.Round(Math.Max(0, (delAt - msg.CreatedAt).TotalSeconds), 2)
                : null;

            if (isOwn)
            {
                ownMsgs++;
                if (isLowNonReply)
                {
                    ownLowNonReply++;
                }

                if (lifeSec is { } s)
                {
                    ownDel++;
                    if (ownLifeSec.Count < 12)
                    {
                        ownLifeSec.Add(s);
                    }
                }
            }
            else
            {
                otherMsgs++;
                if (isLowNonReply)
                {
                    otherLowNonReply++;
                }

                if (lifeSec is { } s)
                {
                    otherDel++;
                    if (otherLifeSec.Count < 12)
                    {
                        otherLifeSec.Add(s);
                    }
                }
            }
        }

        return new ToolActivitySummary(
            OwnThreadMessages: ownMsgs,
            OwnThreadLowInfoNonReply: ownLowNonReply,
            OwnThreadDeleted: ownDel,
            OtherThreadMessages: otherMsgs,
            OtherThreadLowInfoNonReply: otherLowNonReply,
            OtherThreadDeleted: otherDel,
            ReplyExemptMessages: replyExempt,
            OwnDeleteLifeSeconds: ownLifeSec,
            OtherDeleteLifeSeconds: otherLifeSec);
    }

    internal static IReadOnlyList<ToolOwnerConcentrationItem> ComputeOwnerBreakdown(
        IReadOnlyList<CachedForumMessage> messages,
        ulong userId,
        Func<ulong, CachedThreadMeta?> getMeta)
    {
        var buckets = new Dictionary<ulong, (HashSet<ulong> Threads, int Total, int LowNonReply, int Deleted)>();

        foreach (var msg in messages)
        {
            if (msg.MessageId == msg.ThreadId)
            {
                continue;
            }

            var ownerId = getMeta(msg.ThreadId)?.OwnerId ?? 0;
            if (!buckets.TryGetValue(ownerId, out var acc))
            {
                acc = ([], 0, 0, 0);
            }

            acc.Threads.Add(msg.ThreadId);
            acc.Total++;
            if (msg.IsEffectiveLowInfo && !msg.IsReplyToOther && !msg.IsExemptAuthor)
            {
                acc.LowNonReply++;
            }

            if (msg.DeletedAt is not null)
            {
                acc.Deleted++;
            }

            buckets[ownerId] = acc;
        }

        return buckets
            .OrderByDescending(kv => kv.Value.LowNonReply)
            .ThenByDescending(kv => kv.Value.Threads.Count)
            .ThenByDescending(kv => kv.Value.Total)
            .Take(8)
            .Select(kv => new ToolOwnerConcentrationItem(
                OwnerId: kv.Key,
                IsSelf: kv.Key != 0 && kv.Key == userId,
                DistinctThreads: kv.Value.Threads.Count,
                TotalMessages: kv.Value.Total,
                LowInfoNonReplyCount: kv.Value.LowNonReply,
                DeletedCount: kv.Value.Deleted))
            .ToList();
    }

    internal static IReadOnlyList<ToolMutualBumpSignal> ComputeMutualBumpSignals(
        ulong guildId,
        ulong userId,
        IReadOnlyList<CachedForumMessage> suspectMessages,
        IReadOnlyList<ToolOwnerConcentrationItem> ownerBreakdown,
        Func<ulong, CachedThreadMeta?> getMeta,
        ForumMessageCache cache,
        DateTimeOffset since,
        DateTimeOffset? snapshotCutoff)
    {
        var signals = new List<ToolMutualBumpSignal>();

        // 只检查非本人、且嫌疑人在其名下有低信息量交互的 Top 6 贴主，零开销 O(1) 查表
        foreach (var item in ownerBreakdown.Where(o => !o.IsSelf && o.OwnerId != 0 && o.LowInfoNonReplyCount >= 2).Take(6))
        {
            var partnerMsgs = cache.GetUserRecentMessages(
                guildId, item.OwnerId, since, threadId: null, limit: StatisticsMessageLimit, until: snapshotCutoff);
            if (partnerMsgs.Count == 0)
            {
                continue;
            }

            var partnerLowMsgsInSuspect = new List<CachedForumMessage>();
            var partnerLowThreadsInSuspect = new HashSet<ulong>();
            var partnerTotalInSuspect = 0;

            foreach (var pmsg in partnerMsgs)
            {
                if (pmsg.MessageId == pmsg.ThreadId)
                {
                    continue;
                }

                var meta = getMeta(pmsg.ThreadId);
                if (meta is null || meta.OwnerId != userId)
                {
                    continue;
                }

                partnerTotalInSuspect++;
                if (pmsg.IsEffectiveLowInfo && !pmsg.IsReplyToOther && !pmsg.IsExemptAuthor)
                {
                    partnerLowMsgsInSuspect.Add(pmsg);
                    partnerLowThreadsInSuspect.Add(pmsg.ThreadId);
                }
            }

            // 双向都至少需要 2 条低信息量发言，避免单次正常互动被误判为互顶。
            if (partnerLowMsgsInSuspect.Count < 2)
            {
                continue;
            }

            var suspectLowMsgsInPartner = suspectMessages
                .Where(m => m.MessageId != m.ThreadId
                            && m.IsEffectiveLowInfo
                            && !m.IsReplyToOther
                            && !m.IsExemptAuthor
                            && getMeta(m.ThreadId)?.OwnerId == item.OwnerId)
                .ToList();
            if (suspectLowMsgsInPartner.Count < 2)
            {
                continue;
            }

            var suspectLowThreadCount = suspectLowMsgsInPartner.Select(m => m.ThreadId).Distinct().Count();
            var combined = suspectLowMsgsInPartner
                .Concat(partnerLowMsgsInSuspect)
                .OrderBy(m => m.CreatedAt)
                .ToList();
            var spacedAcrossTime = HasSpacedOccurrences(combined, TimeSpan.FromMinutes(30));
            var strong = suspectLowMsgsInPartner.Count >= 3
                         || partnerLowMsgsInSuspect.Count >= 3
                         || suspectLowThreadCount >= 2
                         || partnerLowThreadsInSuspect.Count >= 2
                         || spacedAcrossTime;

            signals.Add(new ToolMutualBumpSignal(
                PartnerUserId: item.OwnerId,
                SuspectLowInfoThreadsInPartner: suspectLowThreadCount,
                PartnerLowInfoThreadsInSuspect: partnerLowThreadsInSuspect.Count,
                PartnerTotalMessagesInSuspect: partnerTotalInSuspect,
                SuspectLowInfoMessagesInPartner: suspectLowMsgsInPartner.Count,
                PartnerLowInfoMessagesInSuspect: partnerLowMsgsInSuspect.Count,
                Strength: strong ? "High" : "Medium"));
        }

        return signals;
    }

    private static bool HasSpacedOccurrences(IReadOnlyList<CachedForumMessage> orderedMessages, TimeSpan gap)
    {
        for (var i = 1; i < orderedMessages.Count; i++)
        {
            if (orderedMessages[i].CreatedAt - orderedMessages[i - 1].CreatedAt >= gap)
            {
                return true;
            }
        }

        return false;
    }

    internal static (int? AgeDays, bool? IsNewThread) ResolveThreadAge(
        CachedThreadMeta? meta,
        DateTimeOffset anchorTime,
        int newThreadMaxAgeDays)
    {
        if (meta is null)
        {
            return (null, null);
        }

        var createdAt = meta.GetEffectiveCreatedAt();
        if (createdAt == DateTimeOffset.MinValue)
        {
            return (null, null);
        }

        var age = anchorTime - createdAt;
        var ageDays = Math.Max(0, (int)Math.Floor(age.TotalDays));
        return (ageDays, age <= TimeSpan.FromDays(newThreadMaxAgeDays));
    }

    private static ToolMessageItem ToToolMessage(
        CachedForumMessage msg,
        CachedThreadMeta? meta,
        ulong suspectUserId,
        DateTimeOffset anchorTime,
        int newThreadMaxAgeDays)
    {
        var ownerId = meta?.OwnerId ?? 0;
        var (ageDays, isNewThread) = ResolveThreadAge(meta, anchorTime, newThreadMaxAgeDays);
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
        double? lifeSec = msg.DeletedAt is { } delAt
            ? Math.Round(Math.Max(0, (delAt - msg.CreatedAt).TotalSeconds), 2)
            : null;

        return new ToolMessageItem(
            MessageId: msg.MessageId,
            ThreadId: msg.ThreadId,
            ThreadOwnerId: ownerId,
            ForumName: meta?.ForumName,
            ThreadAgeDays: ageDays,
            IsNewThread: isNewThread,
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
