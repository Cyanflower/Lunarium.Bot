using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Detection;

/// <summary>规则检测引擎命中后产出的触发上下文，送入 AI 预审队列或合并到已有 Pending 单据。</summary>
public sealed record DetectionTrigger
{
    public required ulong GuildId { get; init; }
    public required ulong UserId { get; init; }
    public required string UserDisplayName { get; init; }
    public required bool IsOpViolation { get; init; }
    public required IReadOnlyList<ModerationRuleKind> MatchedRules { get; init; }
    public required IReadOnlyList<ulong> InvolvedThreadIds { get; init; }
    public required IReadOnlyList<ulong> EvidenceMessageIds { get; init; }
    public required ulong TriggerThreadId { get; init; }
    public required ulong TriggerMessageId { get; init; }
    public required DateTimeOffset DetectedAt { get; init; }
    public required string Summary { get; init; }
}

/// <summary>
/// 论坛防刷屏与反恶意顶帖规则的纯内存确定性检测引擎。
/// <para>
/// 覆盖 4 条规则：
/// 1) 非 OP 同贴 1h 连续相同 strict_key ≥ 3；
/// 2) 非 OP 跨贴 10m 低信息量 ≥ 4 帖；
/// 3) OP 24h 同一大分区（Category）内名下多帖合并低信息量自顶 ≥ 5 次（2m 连发合并）；
/// 4) OP 24h 幽灵顶帖（30m 内自删且 10m 内未补发实质更新）≥ 2 次。
/// </para>
/// </summary>
public sealed class RuleDetectionEngine
{
    private readonly ForumMessageCache _cache;

    public RuleDetectionEngine(ForumMessageCache cache)
    {
        _cache = cache;
    }

    /// <summary>在一条新消息写入缓存后评估 3 条即时消息规则。</summary>
    public DetectionTrigger? EvaluateOnMessage(
        CachedForumMessage current,
        CachedThreadMeta threadMeta,
        RuleThresholds thresholds)
    {
        // 首楼消息（ThreadId == MessageId）是发帖本身，不计入刷屏/顶帖；豁免身份组永不触发规则。
        if (current.MessageId == current.ThreadId || current.IsExemptAuthor)
        {
            return null;
        }

        // 回复他人消息豁免顶帖统计。
        if (current.IsReplyToOther)
        {
            return null;
        }

        var isOp = threadMeta.OwnerId != 0 && threadMeta.OwnerId == current.AuthorId;

        if (isOp)
        {
            return EvaluateOpHighFreqSelfBump(current, threadMeta, thresholds);
        }

        return EvaluateNonOpRules(current, thresholds);
    }

    /// <summary>在一条幽灵顶帖度过 10 分钟观察期后评估 OP 幽灵顶帖规则。</summary>
    public DetectionTrigger? EvaluateGhostBumpConfirmed(
        ConfirmedGhostBump confirmed,
        RuleThresholds thresholds)
    {
        var since = confirmed.DeletedAt - TimeSpan.FromHours(thresholds.GhostBumpWindowHours);
        var recent = _cache.GetRecentGhostBumps(confirmed.GuildId, confirmed.AuthorId, since);

        if (recent.Count < thresholds.GhostBumpMinCount)
        {
            return null;
        }

        var involvedThreads = recent.Select(g => g.ThreadId).Distinct().ToList();
        var evidenceMessages = recent.Select(g => g.MessageId).Distinct().ToList();
        var summary = $"OP 在 {thresholds.GhostBumpWindowHours} 小时内触发 {recent.Count} 次幽灵顶帖（发后 {thresholds.GhostDeleteMaxAgeMinutes} 分钟内删除且 {thresholds.GhostFollowupWaitMinutes} 分钟内未补发实质内容），涉及 {involvedThreads.Count} 个帖子";

        return new DetectionTrigger
        {
            GuildId = confirmed.GuildId,
            UserId = confirmed.AuthorId,
            UserDisplayName = confirmed.AuthorDisplayName,
            IsOpViolation = true,
            MatchedRules = [ModerationRuleKind.OpGhostBump],
            InvolvedThreadIds = involvedThreads,
            EvidenceMessageIds = evidenceMessages,
            TriggerThreadId = confirmed.ThreadId,
            TriggerMessageId = confirmed.MessageId,
            DetectedAt = confirmed.ConfirmedAt,
            Summary = summary,
        };
    }

    private DetectionTrigger? EvaluateNonOpRules(CachedForumMessage current, RuleThresholds thresholds)
    {
        var matchedRules = new List<ModerationRuleKind>(2);
        var involvedThreads = new HashSet<ulong>();
        var evidenceMessages = new List<ulong>();
        var summaries = new List<string>(2);

        // 规则 一.1：同贴 1 小时内连续（无他人插话）发送 ≥ 3 条相同 strict_key 消息
        if (!current.HasSubstantiveMedia && current.StrictKey is not null)
        {
            var repeatCutoff = current.CreatedAt - TimeSpan.FromMinutes(thresholds.NonOpRepeatWindowMinutes);
            var threadMessages = _cache.GetThreadMessages(current.GuildId, current.ThreadId, repeatCutoff);

            var sameKeyMessages = new List<CachedForumMessage>();
            var reachedCurrent = false;

            for (var i = threadMessages.Count - 1; i >= 0; i--)
            {
                var msg = threadMessages[i];
                if (!reachedCurrent)
                {
                    if (msg.MessageId != current.MessageId)
                    {
                        continue;
                    }

                    reachedCurrent = true;
                }

                // 出现其他作者即视为对话，连续游程中断
                if (msg.AuthorId != current.AuthorId)
                {
                    break;
                }

                if (msg.CreatedAt < repeatCutoff)
                {
                    break;
                }

                if (!msg.HasSubstantiveMedia
                    && !msg.IsReplyToOther
                    && !msg.IsExemptAuthor
                    && string.Equals(msg.StrictKey, current.StrictKey, StringComparison.Ordinal))
                {
                    sameKeyMessages.Add(msg);
                }
                else
                {
                    break;
                }
            }

            if (sameKeyMessages.Count >= thresholds.NonOpRepeatMinCount)
            {
                sameKeyMessages.Reverse();
                matchedRules.Add(ModerationRuleKind.NonOpSameThreadRepeat);
                involvedThreads.Add(current.ThreadId);
                evidenceMessages.AddRange(sameKeyMessages.Select(m => m.MessageId));
                summaries.Add($"同贴 {thresholds.NonOpRepeatWindowMinutes} 分钟内连续发送 {sameKeyMessages.Count} 条相同内容");
            }
        }

        // 规则 一.2：跨贴 10 分钟内在 ≥ 4 个不同帖子发送低信息量消息
        if (current.IsEffectiveLowInfo)
        {
            var sweepCutoff = current.CreatedAt - TimeSpan.FromMinutes(thresholds.CrossThreadWindowMinutes);
            var recentUserMsgs = _cache.GetUserRecentMessages(current.GuildId, current.AuthorId, sweepCutoff);

            var nonOpLowMsgs = new List<CachedForumMessage>();
            var distinctThreads = new HashSet<ulong>();

            foreach (var msg in recentUserMsgs)
            {
                if (msg.CreatedAt > current.CreatedAt
                    || msg.MessageId == msg.ThreadId
                    || msg.IsExemptAuthor
                    || !msg.IsEffectiveLowInfo
                    || msg.IsReplyToOther)
                {
                    continue;
                }

                var meta = _cache.GetThreadMeta(current.GuildId, msg.ThreadId);
                if (meta is not null && meta.OwnerId != 0 && meta.OwnerId == current.AuthorId)
                {
                    continue;
                }

                nonOpLowMsgs.Add(msg);
                distinctThreads.Add(msg.ThreadId);
            }

            if (distinctThreads.Count >= thresholds.CrossThreadMinThreads)
            {
                matchedRules.Add(ModerationRuleKind.NonOpCrossThreadSweep);
                foreach (var tid in distinctThreads)
                {
                    involvedThreads.Add(tid);
                }

                evidenceMessages.AddRange(nonOpLowMsgs.Select(m => m.MessageId));
                summaries.Add($"{thresholds.CrossThreadWindowMinutes} 分钟内跨 {distinctThreads.Count} 个不同帖子发送低信息量消息");
            }
        }

        if (matchedRules.Count == 0)
        {
            return null;
        }

        return new DetectionTrigger
        {
            GuildId = current.GuildId,
            UserId = current.AuthorId,
            UserDisplayName = current.AuthorDisplayName,
            IsOpViolation = false,
            MatchedRules = matchedRules,
            InvolvedThreadIds = involvedThreads.ToList(),
            EvidenceMessageIds = evidenceMessages.Distinct().ToList(),
            TriggerThreadId = current.ThreadId,
            TriggerMessageId = current.MessageId,
            DetectedAt = current.CreatedAt,
            Summary = $"非 OP 违规：{string.Join("；", summaries)}",
        };
    }

    private DetectionTrigger? EvaluateOpHighFreqSelfBump(
        CachedForumMessage current,
        CachedThreadMeta currentThreadMeta,
        RuleThresholds thresholds)
    {
        if (!current.IsEffectiveLowInfo)
        {
            return null;
        }

        var windowCutoff = current.CreatedAt - TimeSpan.FromHours(thresholds.OpSelfBumpWindowHours);
        var otherExemptGap = TimeSpan.FromMinutes(thresholds.OpOtherReplyExemptMinutes);
        var burstGap = TimeSpan.FromMinutes(thresholds.BurstMergeMinutes);

        var recentUserMsgs = _cache.GetUserRecentMessages(current.GuildId, current.AuthorId, windowCutoff, limit: 500);
        var ownedMetas = new List<(ulong ThreadId, CachedThreadMeta Meta)>();
        var forumCategoryMap = new Dictionary<ulong, ulong>();

        foreach (var threadId in recentUserMsgs.Select(m => m.ThreadId).Distinct())
        {
            var meta = _cache.GetThreadMeta(current.GuildId, threadId);
            if (meta is null || meta.OwnerId != current.AuthorId)
            {
                continue;
            }

            ownedMetas.Add((threadId, meta));
            if (meta.CategoryId != 0)
            {
                forumCategoryMap.TryAdd(meta.ForumChannelId, meta.CategoryId);
            }
        }

        if (currentThreadMeta.CategoryId != 0)
        {
            forumCategoryMap[currentThreadMeta.ForumChannelId] = currentThreadMeta.CategoryId;
        }

        var currentCategoryId = ResolveCategoryId(currentThreadMeta, forumCategoryMap);
        var ownedThreadIds = ownedMetas
            .Where(x => IsSameBumpCategory(x.Meta, currentThreadMeta, currentCategoryId, forumCategoryMap))
            .Select(x => x.ThreadId)
            .ToList();

        var totalBursts = 0;
        var involvedThreads = new List<ulong>();
        var evidenceMessages = new List<ulong>();
        var currentIncluded = false;

        foreach (var threadId in ownedThreadIds)
        {
            var threadMessages = _cache.GetThreadMessages(current.GuildId, threadId);
            var qualifyingInThread = new List<CachedForumMessage>();

            for (var i = 0; i < threadMessages.Count; i++)
            {
                var msg = threadMessages[i];
                if (msg.CreatedAt < windowCutoff || msg.CreatedAt > current.CreatedAt)
                {
                    continue;
                }

                if (msg.AuthorId != current.AuthorId
                    || msg.MessageId == msg.ThreadId
                    || msg.IsExemptAuthor
                    || !msg.IsEffectiveLowInfo
                    || msg.IsReplyToOther)
                {
                    continue;
                }

                // 检查该帖紧邻的前一条消息：若是他人发言且距今 ≤ 豁免窗口，视为对话豁免
                if (i > 0)
                {
                    var prev = threadMessages[i - 1];
                    if (prev.AuthorId != current.AuthorId
                        && (msg.CreatedAt - prev.CreatedAt) <= otherExemptGap)
                    {
                        continue;
                    }
                }

                qualifyingInThread.Add(msg);
                if (msg.MessageId == current.MessageId)
                {
                    currentIncluded = true;
                }
            }

            if (qualifyingInThread.Count == 0)
            {
                continue;
            }

            // 同帖 2 分钟内连发合并计为 1 次：以 burst 首条消息为锚点，超过 2 分钟的后续消息另起一次 burst
            var burstsInThread = 0;
            DateTimeOffset? burstStart = null;

            foreach (var msg in qualifyingInThread)
            {
                if (burstStart is null || (msg.CreatedAt - burstStart.Value) > burstGap)
                {
                    burstsInThread++;
                    evidenceMessages.Add(msg.MessageId);
                    burstStart = msg.CreatedAt;
                }
            }

            if (burstsInThread > 0)
            {
                totalBursts += burstsInThread;
                involvedThreads.Add(threadId);
            }
        }

        if (!currentIncluded || totalBursts < thresholds.OpSelfBumpMinCount)
        {
            return null;
        }

        return new DetectionTrigger
        {
            GuildId = current.GuildId,
            UserId = current.AuthorId,
            UserDisplayName = current.AuthorDisplayName,
            IsOpViolation = true,
            MatchedRules = [ModerationRuleKind.OpHighFreqSelfBump],
            InvolvedThreadIds = involvedThreads,
            EvidenceMessageIds = evidenceMessages.Distinct().ToList(),
            TriggerThreadId = current.ThreadId,
            TriggerMessageId = current.MessageId,
            DetectedAt = current.CreatedAt,
            Summary = $"OP 在 {thresholds.OpSelfBumpWindowHours} 小时内同一大分区名下 {involvedThreads.Count} 个帖子累计无他人插话自顶 {totalBursts} 次",
        };
    }

    private static ulong ResolveCategoryId(
        CachedThreadMeta meta,
        IReadOnlyDictionary<ulong, ulong> forumCategoryMap)
    {
        if (meta.CategoryId != 0)
        {
            return meta.CategoryId;
        }

        return forumCategoryMap.TryGetValue(meta.ForumChannelId, out var mapped) ? mapped : 0;
    }

    private static bool IsSameBumpCategory(
        CachedThreadMeta meta,
        CachedThreadMeta currentMeta,
        ulong currentCategoryId,
        IReadOnlyDictionary<ulong, ulong> forumCategoryMap)
    {
        var metaCategoryId = ResolveCategoryId(meta, forumCategoryMap);
        if (currentCategoryId != 0)
        {
            // 有 Category 的论坛：同 Category 下的所有论坛帖子合并统计，不同 Category 互不累计。
            return metaCategoryId == currentCategoryId;
        }

        // 未归属分类的旧数据：退化为仅合并同一论坛分区的帖子，避免把不同未分类论坛混在一起。
        return metaCategoryId == 0 && meta.ForumChannelId == currentMeta.ForumChannelId;
    }
}
