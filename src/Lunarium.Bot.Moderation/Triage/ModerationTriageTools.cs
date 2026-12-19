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
        DateTimeOffset? snapshotCutoff = null)
    {
        var anchorTime = referenceTime ?? DateTimeOffset.UtcNow;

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
                    var messages = cache.GetThreadContextAround(guildId, args.ThreadId, args.AroundMessageId, limit, snapshotCutoff);

                    var result = new GetThreadContextResult(
                        ThreadId: args.ThreadId,
                        ForumName: meta?.ForumName,
                        Title: meta?.Title,
                        OwnerId: ownerId,
                        MessageCount: messages.Count,
                        Messages: messages.Select(m => ToToolMessage(m, meta, suspectUserId)).ToList());

                    return Task.FromResult(JsonSerializer.Serialize(result, ModerationJsonContext.Relaxed.GetThreadContextResult));
                }),

            AiToolDefinition.Create(
                name: "get_user_recent_messages",
                description: "查询缓存中某用户近 N 小时（默认 24，最大 24）在监控论坛内的全部发言与删帖记录，并附带确定性统计：活动计数(ActivitySummary)、贴主归属集中度(OwnerBreakdown)、双向互顶信号(MutualBumpSignals)、等间隔周期节律(PeriodicIntervalSignals)与疑似脚本线索提示(ScriptSuspectSignals)。StatsTruncated=true 表示统计仅覆盖最近 500 条，可能不完整。",
                argsTypeInfo: ModerationJsonContext.Relaxed.GetUserRecentMessagesArgs,
                handler: (args, _) =>
                {
                    var hours = Math.Clamp(args.WindowHours ?? 24, 1, 24);
                    var limit = Math.Clamp(args.Limit ?? 40, 1, 60);
                    var since = anchorTime - TimeSpan.FromHours(hours);
                    var window24hSince = anchorTime - TimeSpan.FromHours(24);

                    // 统计分析基于完整窗口（缓存允许最多 500 条），避免因明细分页 limit 导致计数或互顶漏算
                    var allMessages = cache.GetUserRecentMessages(
                        guildId, args.UserId, since, args.ThreadId, limit: StatisticsMessageLimit, until: snapshotCutoff);
                    var statsTruncated = allMessages.Count >= StatisticsMessageLimit;
                    var ghosts = cache.GetRecentGhostBumps(guildId, args.UserId, window24hSince, snapshotCutoff);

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
                    var periodicSignals = ComputePeriodicIntervalSignals(allMessages, GetMeta);
                    var scriptSignals = ComputeScriptSuspectSignals(allMessages, periodicSignals);

                    var tailStart = Math.Max(0, allMessages.Count - limit);
                    var pageItems = allMessages
                        .Skip(tailStart)
                        .Select(m => ToToolMessage(m, GetMeta(m.ThreadId), suspectUserId))
                        .ToList();

                    var result = new GetUserRecentMessagesResult(
                        UserId: args.UserId,
                        WindowHours: hours,
                        TotalMessages: allMessages.Count,
                        DistinctThreads: allMessages.Select(m => m.ThreadId).Distinct().Count(),
                        ConfirmedGhostBumps24h: ghosts.Count,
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

    private static ToolActivitySummary ComputeActivitySummary(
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
        var ownLifeSec = new List<int>();
        var otherLifeSec = new List<int>();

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
            int? lifeSec = msg.DeletedAt is { } delAt
                ? Math.Max(0, (int)Math.Round((delAt - msg.CreatedAt).TotalSeconds))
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

    private static IReadOnlyList<ToolOwnerConcentrationItem> ComputeOwnerBreakdown(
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

    private static IReadOnlyList<ToolMutualBumpSignal> ComputeMutualBumpSignals(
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

    private static IReadOnlyList<ToolPeriodicIntervalSignal> ComputePeriodicIntervalSignals(
        IReadOnlyList<CachedForumMessage> messages,
        Func<ulong, CachedThreadMeta?> getMeta)
    {
        var signals = new List<ToolPeriodicIntervalSignal>();

        foreach (var group in messages
                     .Where(m => m.MessageId != m.ThreadId && m.IsEffectiveLowInfo && !m.IsReplyToOther)
                     .GroupBy(m => m.ThreadId))
        {
            var ordered = group.OrderBy(m => m.CreatedAt).ToList();
            if (ordered.Count < 4)
            {
                continue;
            }

            var intervals = new List<int>(ordered.Count - 1);
            for (var i = 1; i < ordered.Count; i++)
            {
                var diff = (int)Math.Round((ordered[i].CreatedAt - ordered[i - 1].CreatedAt).TotalSeconds);
                if (diff >= 0)
                {
                    intervals.Add(diff);
                }
            }

            if (intervals.Count < 3)
            {
                continue;
            }

            var spanSeconds = (ordered[^1].CreatedAt - ordered[0].CreatedAt).TotalSeconds;
            var min = intervals.Min();
            var max = intervals.Max();
            var avg = intervals.Average();
            var spread = max - min;

            // 高度疑似要求 5 条消息 / 4 个间隔（跨度 ≥15 分钟）且间隔极差极小；
            // 中等疑似要求 4 条消息 / 3 个间隔（跨度 ≥10 分钟），避免仅凭两个碰巧接近的间隔误报。
            var highlyRegular = ordered.Count >= 5
                                && spanSeconds >= 15 * 60
                                && min >= 60
                                && spread <= Math.Min(Math.Max(5, avg * 0.01), 15);
            var moderatelyRegular = ordered.Count >= 4
                                    && spanSeconds >= 10 * 60
                                    && min >= 180
                                    && spread <= Math.Min(Math.Max(10, avg * 0.03), 30);
            if (!highlyRegular && !moderatelyRegular)
            {
                continue;
            }

            signals.Add(new ToolPeriodicIntervalSignal(
                ThreadId: group.Key,
                ThreadOwnerId: getMeta(group.Key)?.OwnerId ?? 0,
                MessageCount: ordered.Count,
                IntervalSeconds: intervals.Take(12).ToList(),
                SpreadSeconds: spread,
                HighlyRegular: highlyRegular));
        }

        return signals;
    }

    private static IReadOnlyList<ToolScriptSignal> ComputeScriptSuspectSignals(
        IReadOnlyList<CachedForumMessage> messages,
        IReadOnlyList<ToolPeriodicIntervalSignal> periodicSignals)
    {
        var signals = new List<ToolScriptSignal>();

        // 1. 单帖等间隔定时节律
        foreach (var periodic in periodicSignals)
        {
            var intervalList = string.Join(", ", periodic.IntervalSeconds.Select(s => $"{s}s"));
            var spread = periodic.SpreadSeconds;

            if (periodic.HighlyRegular)
            {
                signals.Add(new ToolScriptSignal(
                    Kind: "PeriodicSameThread",
                    Strength: "High",
                    Hint: $"强疑似定时脚本：帖 {periodic.ThreadId} 连续 {periodic.MessageCount} 条低信息量消息间隔高度等距 [{intervalList}]（极差 {spread}s），请结合消息内容核实并在反规避中重点标注。"));
            }
            else
            {
                signals.Add(new ToolScriptSignal(
                    Kind: "PeriodicSameThread",
                    Strength: "Medium",
                    Hint: $"疑似周期性定时顶帖：帖 {periodic.ThreadId} 连续 {periodic.MessageCount} 条低信息量消息间隔接近 [{intervalList}]（极差 {spread}s），请结合上下文核实是否为定时操作。"));
            }
        }

        var lowNonReply = messages
            .Where(m => m.MessageId != m.ThreadId && m.IsEffectiveLowInfo && !m.IsReplyToOther)
            .OrderBy(m => m.CreatedAt)
            .ToList();

        // 2. 固定延时快速秒删（≥ 3 条 ≤ 10s 短删，且 ≥ 80% 集中在 [中位数±1s]）
        // 仅明确 DeleteActorKind.Self 可判 High；Unknown 单独降级为 Medium；Moderator 完全排除。
        var selfShortDeleteLives = new List<int>();
        var unknownShortDeleteLives = new List<int>();
        foreach (var msg in lowNonReply)
        {
            if (msg.DeletedAt is not { } delAt)
            {
                continue;
            }

            var life = Math.Max(0, (int)Math.Round((delAt - msg.CreatedAt).TotalSeconds));
            if (life > 10)
            {
                continue;
            }

            switch (msg.DeleteActorKind)
            {
                case DeleteActorKind.Self:
                    selfShortDeleteLives.Add(life);
                    break;
                case DeleteActorKind.Unknown:
                    unknownShortDeleteLives.Add(life);
                    break;
                case DeleteActorKind.Moderator:
                    break;
            }
        }

        if (TryFindConcentratedDeleteBand(selfShortDeleteLives, out var selfInBand, out var selfBandMin, out var selfBandMax))
        {
            var sample = string.Join(", ", selfShortDeleteLives.Take(10).Select(s => $"{s}s"));
            if (selfInBand >= 5)
            {
                signals.Add(new ToolScriptSignal(
                    Kind: "FixedDelaySelfDelete",
                    Strength: "High",
                    Hint: $"强疑似自动秒删脚本或高度机械化操作：近 24h 内已确认自删的 {selfShortDeleteLives.Count} 次低信息量短删中有 {selfInBand} 次高度集中在 {selfBandMin}~{selfBandMax}s 内删除（样本 [{sample}]），请结合上下文核实并在反规避中注明。"));
            }
            else
            {
                signals.Add(new ToolScriptSignal(
                    Kind: "FixedDelaySelfDelete",
                    Strength: "Medium",
                    Hint: $"疑似固定延时自动删帖：近 24h 内已确认自删的 {selfShortDeleteLives.Count} 次低信息量短删集中在 {selfBandMin}~{selfBandMax}s 内（样本 [{sample}]），请结合内容与频次判断是否为自动脚本或手速较快的人工操作。"));
            }
        }

        if (TryFindConcentratedDeleteBand(unknownShortDeleteLives, out var unknownInBand, out var unknownBandMin, out var unknownBandMax))
        {
            var sample = string.Join(", ", unknownShortDeleteLives.Take(10).Select(s => $"{s}s"));
            signals.Add(new ToolScriptSignal(
                Kind: "FixedDelayUnknownDelete",
                Strength: "Medium",
                Hint: $"疑似快速删帖（删除者来源不明，无法确认是否管理员删帖）：近 24h 内 {unknownShortDeleteLives.Count} 次低信息量短删中有 {unknownInBand} 次集中在 {unknownBandMin}~{unknownBandMax}s 内（样本 [{sample}]），请结合上下文谨慎判断，勿直接定性为自删脚本。"));
        }

        // 3. 固定顺序多帖连续循环：2 帖至少 4 轮，3~4 帖至少 3 轮；时间节律规律才判 High，否则仅 Medium。
        if (lowNonReply.Count >= 8)
        {
            var threadSeq = lowNonReply.Select(m => m.ThreadId).ToList();
            var foundCycle = false;

            foreach (var cycleLen in new[] { 4, 3, 2 })
            {
                var minRounds = cycleLen == 2 ? 4 : 3;
                if (foundCycle || threadSeq.Count < cycleLen * minRounds)
                {
                    continue;
                }

                for (var start = 0; start <= threadSeq.Count - cycleLen * minRounds; start++)
                {
                    var block = threadSeq.GetRange(start, cycleLen);
                    if (block.Distinct().Count() != cycleLen)
                    {
                        continue;
                    }

                    var rounds = 1;
                    while (start + (rounds + 1) * cycleLen <= threadSeq.Count)
                    {
                        var offset = start + rounds * cycleLen;
                        var matches = true;
                        for (var j = 0; j < cycleLen; j++)
                        {
                            if (threadSeq[offset + j] != block[j])
                            {
                                matches = false;
                                break;
                            }
                        }

                        if (!matches)
                        {
                            break;
                        }

                        rounds++;
                    }

                    if (rounds >= minRounds)
                    {
                        var roundStartTimes = new List<DateTimeOffset>(rounds);
                        for (var r = 0; r < rounds; r++)
                        {
                            roundStartTimes.Add(lowNonReply[start + r * cycleLen].CreatedAt);
                        }

                        var regularTiming = AreRoundIntervalsRegular(roundStartTimes);
                        var chain = string.Join(" → ", block);
                        if (regularTiming)
                        {
                            signals.Add(new ToolScriptSignal(
                                Kind: "FixedOrderThreadCycle",
                                Strength: "High",
                                Hint: $"强疑似多帖轮巡脚本或机械打卡：按完全相同顺序连续 {rounds} 轮交替顶起 {cycleLen} 个帖子 [{chain}]，且轮次间隔规律，请结合消息内容核实自动化工具或跨号联动行为。"));
                        }
                        else
                        {
                            signals.Add(new ToolScriptSignal(
                                Kind: "FixedOrderThreadCycle",
                                Strength: "Medium",
                                Hint: $"疑似固定顺序多帖循环：按相同顺序连续 {rounds} 轮顶起 {cycleLen} 个帖子 [{chain}]，但轮次间隔不规律，可能为人工操作，请结合上下文谨慎判断。"));
                        }

                        foundCycle = true;
                        break;
                    }
                }
            }
        }

        return signals;
    }

    private static bool TryFindConcentratedDeleteBand(
        IReadOnlyList<int> lives,
        out int inBandCount,
        out int bandMin,
        out int bandMax)
    {
        inBandCount = 0;
        bandMin = 0;
        bandMax = 0;
        if (lives.Count < 3)
        {
            return false;
        }

        var sorted = lives.OrderBy(x => x).ToList();
        var median = sorted[sorted.Count / 2];
        var lower = Math.Max(0, median - 1);
        var upper = median + 1;
        bandMin = lower;
        bandMax = upper;
        inBandCount = lives.Count(s => s >= lower && s <= upper);
        return inBandCount >= 3 && inBandCount * 5 >= lives.Count * 4;
    }

    private static bool AreRoundIntervalsRegular(IReadOnlyList<DateTimeOffset> roundStartTimes)
    {
        if (roundStartTimes.Count < 3)
        {
            return false;
        }

        var intervals = new List<double>(roundStartTimes.Count - 1);
        for (var i = 1; i < roundStartTimes.Count; i++)
        {
            var seconds = (roundStartTimes[i] - roundStartTimes[i - 1]).TotalSeconds;
            if (seconds <= 0)
            {
                return false;
            }

            intervals.Add(seconds);
        }

        var min = intervals.Min();
        var max = intervals.Max();
        var avg = intervals.Average();
        var spread = max - min;
        return spread <= Math.Max(30, avg * 0.10);
    }

    private static ToolMessageItem ToToolMessage(CachedForumMessage msg, CachedThreadMeta? meta, ulong suspectUserId)
    {
        var ownerId = meta?.OwnerId ?? 0;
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
            ThreadOwnerId: ownerId,
            ForumName: meta?.ForumName,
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
