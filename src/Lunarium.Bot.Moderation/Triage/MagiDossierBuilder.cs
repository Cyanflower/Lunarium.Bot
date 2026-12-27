using System.Text;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Triage;

/// <summary>
/// MAGI 合议庭的确定性卷宗组装器与方案 B 声明式补证执行器（纯内存缓存，零 Discord REST 消耗）。
/// </summary>
internal static class MagiDossierBuilder
{
    private const int StatisticsMessageLimit = 500;
    private const int MaxTimelineMessages = 35;
    private const int ContextRadius = 5;
    private const int SupplementRadius = 6;
    private const int MaxPreloadedBlocks = 3;
    private const int MaxSupplementsPerCase = 4;
    private const int MaxDossierChars = 18_000;

    private static readonly TimeZoneInfo DisplayTimeZone = ResolveShanghaiTimeZone();

    /// <summary>组装供 R1 三委员、R2 交锋与 SOLOMON-0 共享的确定性前置案件卷宗。</summary>
    public static string BuildDossier(
        DetectionTrigger trigger,
        int cleanResetDays,
        ForumMessageCache cache,
        ViolationLedgerService ledger,
        ScriptPenaltyService? scriptPenalties,
        DateTimeOffset? snapshotCutoff = null,
        int newThreadMaxAgeDays = 30,
        int burstMergeMinutes = 2)
    {
        var anchorTime = trigger.DetectedAt;
        var since24h = anchorTime - TimeSpan.FromHours(24);
        var guildId = trigger.GuildId;
        var userId = trigger.UserId;

        var allUserMsgs = cache.GetUserRecentMessages(
            guildId, userId, since24h, threadId: null, limit: StatisticsMessageLimit, until: snapshotCutoff);
        var statsTruncated = allUserMsgs.Count >= StatisticsMessageLimit;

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

        var activity = ModerationTriageTools.ComputeActivitySummary(allUserMsgs, userId, GetMeta);
        var ownerBreakdown = ModerationTriageTools.ComputeOwnerBreakdown(allUserMsgs, userId, GetMeta);
        var mutualSignals = ModerationTriageTools.ComputeMutualBumpSignals(
            guildId, userId, allUserMsgs, ownerBreakdown, GetMeta, cache, since24h, snapshotCutoff);
        var periodicMatches = ScriptPatternDetector.ComputePeriodicIntervalMatches(allUserMsgs, GetMeta, burstMergeMinutes);
        var deleteMatches = ScriptPatternDetector.ComputeFixedDelayDeleteMatches(allUserMsgs);
        var cycleMatches = ScriptPatternDetector.ComputeFixedOrderCycleMatches(allUserMsgs, burstMergeMinutes);
        var scriptSignals = ScriptPatternDetector.BuildToolScriptSignals(periodicMatches, deleteMatches, cycleMatches);

        var userStatus = ledger.GetUserStatus(guildId, userId, cleanResetDays, anchorTime);
        var scriptStatus = scriptPenalties?.GetUserStatus(guildId, userId, anchorTime) ?? ScriptPenaltyService.EmptyStatus();

        var lows = allUserMsgs
            .Where(m => m.MessageId != m.ThreadId && m.IsEffectiveLowInfo && !m.IsReplyToOther && !m.IsExemptAuthor)
            .ToList();
        var oldOwn = new List<CachedForumMessage>();
        var newOwn = new List<CachedForumMessage>();
        var nonOwn = new List<CachedForumMessage>();

        foreach (var msg in lows)
        {
            var meta = GetMeta(msg.ThreadId);
            if (meta is not null && meta.OwnerId == userId)
            {
                var (_, isNew) = ModerationTriageTools.ResolveThreadAge(meta, anchorTime, newThreadMaxAgeDays);
                if (isNew == true)
                {
                    newOwn.Add(msg);
                }
                else
                {
                    oldOwn.Add(msg);
                }
            }
            else
            {
                nonOwn.Add(msg);
            }
        }

        var deletedLowCount = lows.Count(m => m.DeletedAt is not null);
        var rulesText = string.Join(", ", trigger.MatchedRules.Select(r => $"{r}（{r.DescribeForStaff()}）"));

        var sb = new StringBuilder(6144);
        sb.AppendLine($"# 案件卷宗 [UserId={userId}]");
        sb.AppendLine($"- 嫌疑人: {SanitizeInline(trigger.UserDisplayName, 40)} (UserId={userId})");
        sb.AppendLine($"- 涉事身份: {(trigger.IsOpViolation ? "OP（帖子作者）" : "非 OP（回帖用户）")}");
        sb.AppendLine($"- 截止研判时间: {FormatShanghai(anchorTime)} (+08:00)");
        sb.AppendLine($"- 触发规则: {rulesText}");
        sb.AppendLine($"- 规则摘要: {SanitizeInline(trigger.Summary, 300)}");
        sb.AppendLine($"- 历史常规违规: {userStatus.ActiveStreakCount} 次活跃（常规推荐第 {userStatus.RecommendedTier} 档，{cleanResetDays} 天无新违规清零）");
        sb.AppendLine(scriptStatus.ActiveRecordCount > 0
            ? $"- 历史脚本处罚档案（永久留存）: {scriptStatus.ActiveRecordCount} 条有效，最高第 {scriptStatus.MaxEffectiveTier} 档"
            : "- 历史脚本处罚档案（永久留存）: 无");
        if (statsTruncated)
        {
            sb.AppendLine($"- ⚠️ 统计提示: 近 24 小时发言超过 {StatisticsMessageLimit} 条，统计仅覆盖最近 {StatisticsMessageLimit} 条");
        }

        sb.AppendLine();
        sb.AppendLine("## 1. 规则与活动摘要（24小时窗口）");
        sb.AppendLine($"- 总发言: {allUserMsgs.Count} 条（自己帖 {activity.OwnThreadMessages} 条 / 他人帖 {activity.OtherThreadMessages} 条 / Reply豁免 {activity.ReplyExemptMessages} 条）");
        sb.AppendLine($"- 有效低信息非Reply拆解: 自己老帖(>{newThreadMaxAgeDays}d) {oldOwn.Count} 条({oldOwn.Select(m => m.ThreadId).Distinct().Count()}贴) | 自己新帖(≤{newThreadMaxAgeDays}d) {newOwn.Count} 条({newOwn.Select(m => m.ThreadId).Distinct().Count()}贴) | 他人帖子 {nonOwn.Count} 条({nonOwn.Select(m => m.ThreadId).Distinct().Count()}贴)");
        sb.AppendLine($"- 低信息已删数: {deletedLowCount}/{lows.Count} 条");
        if (activity.OwnDeleteLifeSeconds.Count > 0)
        {
            sb.AppendLine($"- 自帖删除存活秒数样本: [{string.Join(", ", activity.OwnDeleteLifeSeconds.Select(FormatSampleSeconds))}]");
        }

        if (activity.OtherDeleteLifeSeconds.Count > 0)
        {
            sb.AppendLine($"- 他人帖删除存活秒数样本: [{string.Join(", ", activity.OtherDeleteLifeSeconds.Select(FormatSampleSeconds))}]");
        }

        sb.AppendLine();
        sb.AppendLine("## 2. 贴主归属分布与双向互顶信号");
        if (ownerBreakdown.Count == 0)
        {
            sb.AppendLine("  - 无");
        }
        else
        {
            foreach (var item in ownerBreakdown.Take(6))
            {
                var tag = item.IsSelf ? $"本人(OP, uid={item.OwnerId})" : $"他人OP(uid={item.OwnerId})";
                sb.AppendLine($"  - {tag}: 低信息非Reply {item.LowInfoNonReplyCount} 条 / 总 {item.TotalMessages} 条 / 跨 {item.DistinctThreads} 贴 / 已删 {item.DeletedCount} 条");
            }
        }

        if (mutualSignals.Count == 0)
        {
            sb.AppendLine("  - 双向互顶信号: 无");
        }
        else
        {
            foreach (var sig in mutualSignals)
            {
                sb.AppendLine($"  - 双向互顶[Strength={sig.Strength}]: 对方 uid={sig.PartnerUserId}（嫌疑人在对方贴低信息 {sig.SuspectLowInfoMessagesInPartner} 条/{sig.SuspectLowInfoThreadsInPartner} 贴；对方在嫌疑人贴低信息 {sig.PartnerLowInfoMessagesInSuspect} 条/{sig.PartnerLowInfoThreadsInSuspect} 贴）");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## 3. 疑似脚本检测信号");
        if (scriptSignals.Count == 0)
        {
            sb.AppendLine("  - 无明显机械脚本信号");
        }
        else
        {
            foreach (var sig in scriptSignals)
            {
                sb.AppendLine($"  - {sig.Kind}[Strength={sig.Strength}]: {sig.Hint}");
            }
        }

        // 近 24 小时时间线（最新 35 条）
        var tailStart = Math.Max(0, allUserMsgs.Count - MaxTimelineMessages);
        var tailMsgs = allUserMsgs.Skip(tailStart).ToList();
        sb.AppendLine();
        sb.AppendLine($"## 4. 嫌疑人近24小时时间线（最新 {tailMsgs.Count}/{allUserMsgs.Count} 条）");
        foreach (var msg in tailMsgs)
        {
            var meta = GetMeta(msg.ThreadId);
            var isOp = meta is not null && meta.OwnerId == userId;
            var (ageDays, isNew) = ModerationTriageTools.ResolveThreadAge(meta, anchorTime, newThreadMaxAgeDays);
            var ageTag = ageDays is null
                ? "帖龄未知"
                : (isNew == true ? $"新帖{ageDays}d" : $"老帖{ageDays}d");
            var flags = BuildMessageFlags(msg);
            var title = SanitizeInline(meta?.Title ?? $"Thread#{msg.ThreadId}", 20);
            var content = SanitizeInline(msg.Content, 65);
            sb.AppendLine($"  [{FormatShanghai(msg.CreatedAt)}] tid={msg.ThreadId} mid={msg.MessageId} [{(isOp ? "OP" : "非OP")}|{ageTag}|{flags}] 《{title}》: {content}");
        }

        // 触发点与关键帖子 ±5 上下文预装
        sb.AppendLine();
        sb.AppendLine("## 5. 触发点与关键帖子前后文预装");
        var anchors = CollectTriggerAnchors(trigger, oldOwn, burstMergeMinutes);
        var seenSlices = new HashSet<(ulong ThreadId, ulong FirstId, ulong LastId)>();
        var appendedBlocks = 0;

        foreach (var (threadId, aroundMsgId, label) in anchors)
        {
            if (appendedBlocks >= MaxPreloadedBlocks)
            {
                break;
            }

            var slice = GetWindowSlice(cache, guildId, threadId, aroundMsgId, ContextRadius, snapshotCutoff);
            if (slice.Count == 0)
            {
                continue;
            }

            var key = (threadId, slice[0].MessageId, slice[^1].MessageId);
            if (!seenSlices.Add(key))
            {
                continue;
            }

            AppendThreadSlice(sb, slice, GetMeta(threadId), userId, $"触发点前后文（{label}）");
            appendedBlocks++;
        }

        // 若预装不足 2 块，补充低信息最活跃帖子尾部前后文
        if (appendedBlocks < 2)
        {
            var topThreads = lows
                .GroupBy(m => m.ThreadId)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key);

            foreach (var threadId in topThreads)
            {
                if (appendedBlocks >= 2)
                {
                    break;
                }

                var slice = cache.GetThreadContextAround(guildId, threadId, aroundMessageId: null, limit: 14, until: snapshotCutoff);
                if (slice.Count == 0)
                {
                    continue;
                }

                var key = (threadId, slice[0].MessageId, slice[^1].MessageId);
                if (!seenSlices.Add(key))
                {
                    continue;
                }

                AppendThreadSlice(sb, slice, GetMeta(threadId), userId, "主要涉事帖近期前后文");
                appendedBlocks++;
            }
        }

        if (appendedBlocks == 0)
        {
            sb.AppendLine("  - 缓存中暂无可展开的上下文记录");
        }

        var result = sb.ToString();
        return result.Length <= MaxDossierChars
            ? result
            : result[..MaxDossierChars] + "\n...[卷宗过长已截断]";
    }

    /// <summary>
    /// 方案 B：汇总、去重并严格白名单校验 R1 委员的声明式补证请求，
    /// 从内存缓存同步拉取并拼成全体节点共享的补充查证卷宗。
    /// </summary>
    public static (string SupplementalText, List<CouncilSupplementItem> Metadata) FulfillEvidenceRequests(
        DetectionTrigger trigger,
        IReadOnlyDictionary<string, IReadOnlyList<MagiEvidenceRequest>> requestsByRole,
        ForumMessageCache cache,
        DateTimeOffset? snapshotCutoff = null)
    {
        var guildId = trigger.GuildId;
        var suspectUserId = trigger.UserId;
        var since24h = trigger.DetectedAt - TimeSpan.FromHours(24);

        var dedup = new Dictionary<(string Tool, ulong TargetId, ulong? AroundMessageId), (List<string> Roles, string Reason)>();
        foreach (var (role, reqs) in requestsByRole)
        {
            foreach (var req in reqs.Take(2))
            {
                var tool = req.Tool.Trim();
                if (tool is not ("get_thread_context" or "get_user_recent_messages"))
                {
                    continue;
                }

                if (!ulong.TryParse(req.TargetId.Trim(), out var targetId) || targetId == 0)
                {
                    continue;
                }

                ulong? aroundMid = null;
                if (!string.IsNullOrWhiteSpace(req.AroundMessageId)
                    && ulong.TryParse(req.AroundMessageId.Trim(), out var parsedMid)
                    && parsedMid != 0)
                {
                    aroundMid = parsedMid;
                }

                var reason = SanitizeInline(req.Reason ?? string.Empty, 80);
                var key = (tool, targetId, tool == "get_thread_context" ? aroundMid : null);
                if (!dedup.TryGetValue(key, out var entry))
                {
                    dedup[key] = ([role], reason);
                }
                else if (!entry.Roles.Contains(role, StringComparer.Ordinal))
                {
                    entry.Roles.Add(role);
                }
            }
        }

        var blocks = new List<string>();
        var metadata = new List<CouncilSupplementItem>();

        foreach (var ((tool, targetId, aroundMid), (roles, reason)) in dedup.Take(MaxSupplementsPerCase))
        {
            var requestedBy = string.Join('+', roles);
            if (tool == "get_thread_context")
            {
                var meta = cache.GetThreadMeta(guildId, targetId);
                if (meta is null)
                {
                    blocks.Add($"### 补充查证（{requestedBy} 请求 get_thread_context tid={targetId}）：本服缓存中无此帖子");
                    metadata.Add(new CouncilSupplementItem
                    {
                        RequestedBy = requestedBy,
                        Tool = tool,
                        TargetId = targetId.ToString(),
                        AroundMessageId = aroundMid?.ToString(),
                        Reason = reason,
                        RowCount = 0,
                    });
                    continue;
                }

                var slice = GetWindowSlice(cache, guildId, targetId, aroundMid, SupplementRadius, snapshotCutoff);
                var blockSb = new StringBuilder();
                if (slice.Count == 0)
                {
                    blockSb.Append($"### 补充查证（{requestedBy} 请求 get_thread_context tid={targetId} mid={aroundMid}）：缓存中无匹配消息");
                }
                else
                {
                    AppendThreadSlice(
                        blockSb,
                        slice,
                        meta,
                        suspectUserId,
                        $"补充查证（{requestedBy} 请求，理由：{(reason.Length == 0 ? "补充上下文" : reason)}）");
                }

                blocks.Add(blockSb.ToString().TrimEnd());
                metadata.Add(new CouncilSupplementItem
                {
                    RequestedBy = requestedBy,
                    Tool = tool,
                    TargetId = targetId.ToString(),
                    AroundMessageId = aroundMid?.ToString(),
                    Reason = reason,
                    RowCount = slice.Count,
                });
            }
            else if (tool == "get_user_recent_messages")
            {
                var otherMsgs = cache.GetUserRecentMessages(
                    guildId, targetId, since24h, threadId: null, limit: StatisticsMessageLimit, until: snapshotCutoff);
                var otherLows = otherMsgs
                    .Where(m => m.MessageId != m.ThreadId && m.IsEffectiveLowInfo && !m.IsReplyToOther && !m.IsExemptAuthor)
                    .ToList();
                var onSuspect = otherLows.Count(m => cache.GetThreadMeta(guildId, m.ThreadId)?.OwnerId == suspectUserId);
                var onSelf = otherLows.Count(m => cache.GetThreadMeta(guildId, m.ThreadId)?.OwnerId == targetId);

                var blockSb = new StringBuilder();
                blockSb.AppendLine($"### 补充查证（{requestedBy} 请求 get_user_recent_messages uid={targetId}，理由：{(reason.Length == 0 ? "核查关联用户活动" : reason)}）");
                blockSb.AppendLine($"  - 该用户24h总发言: {otherMsgs.Count} 条，有效低信息非Reply: {otherLows.Count} 条（发在自己帖 {onSelf} 条，发在嫌疑人帖 {onSuspect} 条）");

                foreach (var msg in otherMsgs.TakeLast(15))
                {
                    var meta = cache.GetThreadMeta(guildId, msg.ThreadId);
                    var ownerTag = meta is null
                        ? "他人帖"
                        : (meta.OwnerId == targetId ? "自帖" : (meta.OwnerId == suspectUserId ? "嫌疑人帖" : "他人帖"));
                    var kind = msg.IsEffectiveLowInfo ? "低信息" : "实质";
                    var title = SanitizeInline(meta?.Title ?? $"Thread#{msg.ThreadId}", 18);
                    var content = SanitizeInline(msg.Content, 60);
                    blockSb.AppendLine($"  [{FormatShanghai(msg.CreatedAt)}] [{ownerTag}|{kind}] 《{title}》: {content}");
                }

                blocks.Add(blockSb.ToString().TrimEnd());
                metadata.Add(new CouncilSupplementItem
                {
                    RequestedBy = requestedBy,
                    Tool = tool,
                    TargetId = targetId.ToString(),
                    Reason = reason,
                    RowCount = otherMsgs.Count,
                });
            }
        }

        if (blocks.Count == 0)
        {
            return (string.Empty, metadata);
        }

        var text = "## 补充查证卷宗（由 R1 委员声明式发起，已同步公开给全体节点）\n" + string.Join("\n\n", blocks);
        return (text, metadata);
    }

    private static List<(ulong ThreadId, ulong? AroundMessageId, string Label)> CollectTriggerAnchors(
        DetectionTrigger trigger,
        IReadOnlyList<CachedForumMessage> oldOwnMessages,
        int burstMergeMinutes)
    {
        var anchors = new List<(ulong ThreadId, ulong? AroundMessageId, string Label)>();

        if (trigger.TriggerThreadId != 0 && trigger.TriggerMessageId != 0)
        {
            anchors.Add((trigger.TriggerThreadId, trigger.TriggerMessageId, "触发消息现场"));
        }

        // 针对老帖短间隔场景，额外预装最短 2 次冷却触发点的 ±5 上下文（解决类似 C08 的对话误报盲区）
        var mergeWindow = TimeSpan.FromMinutes(Math.Max(1, burstMergeMinutes));
        var shortGaps = new List<(double GapMinutes, ulong ThreadId, ulong MessageId)>();

        foreach (var group in oldOwnMessages.GroupBy(m => m.ThreadId))
        {
            var ordered = group.OrderBy(m => m.CreatedAt).ThenBy(m => m.MessageId).ToList();
            var burstStarts = new List<CachedForumMessage>();
            DateTimeOffset? anchorAt = null;
            foreach (var msg in ordered)
            {
                if (anchorAt is null || msg.CreatedAt - anchorAt.Value > mergeWindow)
                {
                    anchorAt = msg.CreatedAt;
                    burstStarts.Add(msg);
                }
            }

            for (var i = 1; i < burstStarts.Count; i++)
            {
                var gap = (burstStarts[i].CreatedAt - burstStarts[i - 1].CreatedAt).TotalMinutes;
                if (gap < 110)
                {
                    shortGaps.Add((gap, burstStarts[i].ThreadId, burstStarts[i].MessageId));
                }
            }
        }

        foreach (var (gap, threadId, msgId) in shortGaps.OrderBy(x => x.GapMinutes).Take(2))
        {
            anchors.Add((threadId, msgId, $"老帖短间隔({gap:0.0}m)触发点"));
        }

        return anchors;
    }

    private static IReadOnlyList<CachedForumMessage> GetWindowSlice(
        ForumMessageCache cache,
        ulong guildId,
        ulong threadId,
        ulong? aroundMessageId,
        int radius,
        DateTimeOffset? snapshotCutoff)
    {
        var limit = aroundMessageId is null ? 14 : Math.Clamp(radius * 2 + 2, 4, 24);
        return cache.GetThreadContextAround(guildId, threadId, aroundMessageId, limit, snapshotCutoff);
    }

    private static void AppendThreadSlice(
        StringBuilder sb,
        IReadOnlyList<CachedForumMessage> slice,
        CachedThreadMeta? meta,
        ulong suspectUserId,
        string heading)
    {
        var title = SanitizeInline(meta?.Title ?? $"Thread#{slice[0].ThreadId}", 30);
        var forumName = SanitizeInline(meta?.ForumName ?? "?", 20);
        var ownerDesc = meta is null || meta.OwnerId == 0
            ? "未知"
            : (meta.OwnerId == suspectUserId ? "嫌疑人" : meta.OwnerId.ToString());

        sb.AppendLine($"### {heading}：《{title}》（ThreadId={slice[0].ThreadId} | 区:{forumName} | OP={ownerDesc}）");
        foreach (var msg in slice)
        {
            var who = msg.AuthorId == suspectUserId
                ? (meta?.OwnerId == suspectUserId ? "[嫌疑人/OP]" : "[嫌疑人]")
                : (meta?.OwnerId == msg.AuthorId ? "[OP]" : "[他人]");
            var content = SanitizeInline(msg.Content, 70);
            sb.AppendLine($"  [{FormatShanghai(msg.CreatedAt)}] mid={msg.MessageId} {who}({BuildMessageFlags(msg)}): {content}");
        }
    }

    private static string BuildMessageFlags(CachedForumMessage msg)
    {
        var parts = new List<string>(4);
        if (msg.IsReplyToOther)
        {
            parts.Add("Reply");
        }

        parts.Add(msg.IsEffectiveLowInfo ? "低信息" : $"实质({msg.VisibleCharCount}字)");

        if (msg.HasSubstantiveMedia && !string.IsNullOrWhiteSpace(msg.MediaSummary))
        {
            parts.Add($"附件:{msg.MediaSummary}");
        }

        if (msg.DeletedAt is { } delAt)
        {
            var lifeSec = Math.Max(0, (delAt - msg.CreatedAt).TotalSeconds);
            var lifeText = lifeSec < 60
                ? $"{lifeSec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}s"
                : $"{(int)Math.Round(lifeSec)}s";
            var actor = msg.DeleteActorKind switch
            {
                DeleteActorKind.Self => "自删",
                DeleteActorKind.Moderator => "管理删",
                _ => "来源不明",
            };
            parts.Add($"已删{lifeText}/{actor}");
        }

        return string.Join('/', parts);
    }

    private static string FormatSampleSeconds(double seconds) =>
        seconds < 60
            ? $"{seconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}s"
            : $"{(int)Math.Round(seconds)}s";

    private static string FormatShanghai(DateTimeOffset timestamp) =>
        TimeZoneInfo.ConvertTime(timestamp, DisplayTimeZone).ToString("MM-dd HH:mm:ss");

    private static string SanitizeInline(string? text, int maxLength)
    {
        var flattened = (text ?? string.Empty).ReplaceLineEndings(" ").Trim();
        if (flattened.Length <= maxLength)
        {
            return flattened;
        }

        var len = Math.Max(0, maxLength);
        if (len > 0 && char.IsHighSurrogate(flattened[len - 1]))
        {
            len--;
        }

        return flattened[..len] + "…";
    }

    private static TimeZoneInfo ResolveShanghaiTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "China Standard Time", "CST");
        }
    }
}
