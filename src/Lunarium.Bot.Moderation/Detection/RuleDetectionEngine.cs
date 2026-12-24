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
/// 论坛防刷屏与顶帖规范（试行版）的纯内存确定性检测引擎。
/// <para>
/// 覆盖 6 条规则（已删消息继续留在 24h 滑窗内参与计数）：
/// 1) 非 OP 单帖超频顶帖（不区分新老帖，按 2m burst 合并：1h &gt; 2 或 24h &gt; 12）；
/// 2) 非 OP 跨帖连续扫版（10m 内 ≥ 16 贴）；
/// 3) OP 30 天内新帖单帖超频（1h &gt; 2 或 24h &gt; 12）；
/// 4) OP 超过 30 天老帖单帖冷却（&lt; 60m 单次立即触发；60~110m 24h 累计 ≥ 2 次）；
/// 5) OP 超过 30 天老帖同大分区多作品双滑窗 A/B 节奏（均不满足 110m≤5 与 345m≤15）；
/// 6) 全员疑似自动化脚本顶帖（高度等间隔周期 / 高频固定延时自删 / 规律多帖轮巡）。
/// </para>
/// </summary>
public sealed class RuleDetectionEngine
{
    private const int UserWindowLimit = 500;
    private readonly ForumMessageCache _cache;

    public RuleDetectionEngine(ForumMessageCache cache)
    {
        _cache = cache;
    }

    /// <summary>在一条新消息写入缓存后评估常规规则与全员脚本节律规则。</summary>
    public DetectionTrigger? EvaluateOnMessage(
        CachedForumMessage current,
        CachedThreadMeta threadMeta,
        RuleThresholds thresholds)
    {
        // 首楼消息（ThreadId == MessageId）、豁免身份组与 Reply 他人消息均不计入刷屏/顶帖。
        if (current.MessageId == current.ThreadId || current.IsExemptAuthor || current.IsReplyToOther)
        {
            return null;
        }

        if (!current.IsEffectiveLowInfo)
        {
            return null;
        }

        var isOp = threadMeta.OwnerId != 0 && threadMeta.OwnerId == current.AuthorId;
        var matchedRules = new List<ModerationRuleKind>(3);
        var involvedThreads = new HashSet<ulong>();
        var evidenceMessages = new List<ulong>();
        var summaries = new List<string>(3);

        var recent24hCutoff = current.CreatedAt - TimeSpan.FromHours(24);
        var recentUserMsgs = _cache.GetUserRecentMessages(
            current.GuildId, current.AuthorId, recent24hCutoff, limit: UserWindowLimit, until: current.CreatedAt);

        if (isOp)
        {
            EvaluateOpRules(current, threadMeta, thresholds, recentUserMsgs, matchedRules, involvedThreads, evidenceMessages, summaries);
        }
        else
        {
            EvaluateNonOpRules(current, thresholds, recentUserMsgs, matchedRules, involvedThreads, evidenceMessages, summaries);
        }

        EvaluateScriptRulesOnMessage(current, thresholds, recentUserMsgs, matchedRules, involvedThreads, evidenceMessages, summaries);

        if (matchedRules.Count == 0)
        {
            return null;
        }

        // 若仅命中全员脚本规则，按涉事帖是否全部归属嫌疑人判定 IsOpViolation。
        var effectiveIsOp = isOp;
        if (matchedRules.Count == 1 && matchedRules[0] == ModerationRuleKind.ScriptPatternSuspected)
        {
            effectiveIsOp = AreAllThreadsOwnedBy(current.GuildId, current.AuthorId, involvedThreads);
        }

        return new DetectionTrigger
        {
            GuildId = current.GuildId,
            UserId = current.AuthorId,
            UserDisplayName = current.AuthorDisplayName,
            IsOpViolation = effectiveIsOp,
            MatchedRules = matchedRules,
            InvolvedThreadIds = involvedThreads.ToList(),
            EvidenceMessageIds = evidenceMessages.Distinct().ToList(),
            TriggerThreadId = current.ThreadId,
            TriggerMessageId = current.MessageId,
            DetectedAt = current.CreatedAt,
            Summary = string.Join("；", summaries),
        };
    }

    /// <summary>在一条 ≤ 10s 的低信息量自删消息落库后，评估固定延时高频秒删脚本规则。</summary>
    public DetectionTrigger? EvaluateScriptOnShortSelfDelete(
        CachedForumMessage deletedMessage,
        RuleThresholds thresholds)
    {
        if (deletedMessage.MessageId == deletedMessage.ThreadId
            || deletedMessage.IsExemptAuthor
            || deletedMessage.IsReplyToOther
            || !deletedMessage.IsEffectiveLowInfo
            || deletedMessage.DeleteActorKind != DeleteActorKind.Self
            || deletedMessage.DeletedAt is not { } deletedAt)
        {
            return null;
        }

        var life = (deletedAt - deletedMessage.CreatedAt).TotalSeconds;
        if (life < 0 || life > ScriptPatternDetector.ShortDeleteMaxSeconds)
        {
            return null;
        }

        var cutoff = deletedAt - TimeSpan.FromHours(24);
        var recentUserMsgs = _cache.GetUserRecentMessages(
            deletedMessage.GuildId, deletedMessage.AuthorId, cutoff, limit: UserWindowLimit, until: deletedAt);
        var matches = ScriptPatternDetector.ComputeFixedDelayDeleteMatches(recentUserMsgs);
        var highSelf = matches.FirstOrDefault(m => m.Kind == "FixedDelaySelfDelete" && m.Strength == "High");
        if (highSelf is null || !highSelf.EvidenceMessageIds.Contains(deletedMessage.MessageId))
        {
            return null;
        }

        var involvedThreads = highSelf.InvolvedThreadIds;
        var isOpViolation = AreAllThreadsOwnedBy(deletedMessage.GuildId, deletedMessage.AuthorId, involvedThreads);

        return new DetectionTrigger
        {
            GuildId = deletedMessage.GuildId,
            UserId = deletedMessage.AuthorId,
            UserDisplayName = deletedMessage.AuthorDisplayName,
            IsOpViolation = isOpViolation,
            MatchedRules = [ModerationRuleKind.ScriptPatternSuspected],
            InvolvedThreadIds = involvedThreads,
            EvidenceMessageIds = highSelf.EvidenceMessageIds,
            TriggerThreadId = deletedMessage.ThreadId,
            TriggerMessageId = deletedMessage.MessageId,
            DetectedAt = deletedAt,
            Summary = $"疑似自动秒删脚本：24 小时内已确认自删 {highSelf.TotalShortDeletes} 次低信息量短删，其中 {highSelf.InBandCount} 次集中在 {highSelf.BandMinSeconds}~{highSelf.BandMaxSeconds}s 内删除",
        };
    }

    private void EvaluateOpRules(
        CachedForumMessage current,
        CachedThreadMeta currentThreadMeta,
        RuleThresholds thresholds,
        IReadOnlyList<CachedForumMessage> recentUserMsgs,
        List<ModerationRuleKind> matchedRules,
        HashSet<ulong> involvedThreads,
        List<ulong> evidenceMessages,
        List<string> summaries)
    {
        var windowCutoff = current.CreatedAt - TimeSpan.FromHours(24);
        var otherExemptGap = TimeSpan.FromMinutes(thresholds.OpOtherReplyExemptMinutes);
        var isNewThread = IsNewThread(currentThreadMeta, current.CreatedAt, thresholds.NewThreadMaxAgeDays);

        if (isNewThread)
        {
            var bursts = ExtractSingleThreadBumpBursts(current.GuildId, current.ThreadId, current.AuthorId, windowCutoff, current.CreatedAt, otherExemptGap, thresholds.BurstMergeMinutes);
            var currentBurst = bursts.FirstOrDefault(b => b.MessageIds.Contains(current.MessageId));
            if (currentBurst.FirstMessageId == 0)
            {
                return;
            }

            // 仅在新 burst 开启时评估频率，避免同一 2m burst 内的第二条拆分发言重复触发
            if (currentBurst.FirstMessageId != current.MessageId)
            {
                return;
            }

            var hourCutoff = current.CreatedAt - TimeSpan.FromHours(1);
            var hourBursts = bursts.Where(b => b.FirstAt >= hourCutoff).ToList();
            var exceedHour = hourBursts.Count > thresholds.NewThreadMaxPerHour;
            var exceedDay = bursts.Count > thresholds.NewThreadMaxPerDay;

            if (exceedHour || exceedDay)
            {
                matchedRules.Add(ModerationRuleKind.OpNewThreadFreq);
                involvedThreads.Add(current.ThreadId);
                var chosen = exceedDay ? bursts : hourBursts;
                evidenceMessages.AddRange(chosen.Select(b => b.FirstMessageId));

                var detail = exceedHour && exceedDay
                    ? $"1 小时内 {hourBursts.Count} 次（上限 {thresholds.NewThreadMaxPerHour}），24 小时内 {bursts.Count} 次（上限 {thresholds.NewThreadMaxPerDay}）"
                    : exceedHour
                        ? $"1 小时内纯自顶 {hourBursts.Count} 次（保护期底线 ≤ {thresholds.NewThreadMaxPerHour} 次）"
                        : $"24 小时内纯自顶 {bursts.Count} 次（保护期底线 ≤ {thresholds.NewThreadMaxPerDay} 次）";
                summaries.Add($"OP 新帖单帖超频：{detail}");
            }

            return;
        }

        // ── 老帖（超过 NewThreadMaxAgeDays 天）：单帖冷却 + 同大分区多老帖双滑窗 A/B 节奏 ──
        var currentThreadBursts = ExtractSingleThreadBumpBursts(
            current.GuildId, current.ThreadId, current.AuthorId, windowCutoff, current.CreatedAt, otherExemptGap, thresholds.BurstMergeMinutes);
        var currentOldBurstIndex = currentThreadBursts.FindIndex(b => b.FirstMessageId == current.MessageId);
        if (currentOldBurstIndex < 0)
        {
            return;
        }

        // 1. 老帖单帖冷却
        if (currentOldBurstIndex >= 1)
        {
            var prev = currentThreadBursts[currentOldBurstIndex - 1];
            var curr = currentThreadBursts[currentOldBurstIndex];
            var gapMinutes = (curr.FirstAt - prev.LastAt).TotalMinutes;

            var immediateHit = gapMinutes < thresholds.OldThreadImmediateCooldownMinutes;
            var softHit = false;
            var softViolationCount = 0;

            if (!immediateHit && gapMinutes < thresholds.OldThreadSoftCooldownMinutes)
            {
                var softEvidence = new List<ulong>();
                for (var i = 1; i < currentThreadBursts.Count; i++)
                {
                    var g = (currentThreadBursts[i].FirstAt - currentThreadBursts[i - 1].LastAt).TotalMinutes;
                    if (g < thresholds.OldThreadSoftCooldownMinutes)
                    {
                        softViolationCount++;
                        softEvidence.Add(currentThreadBursts[i - 1].FirstMessageId);
                        softEvidence.Add(currentThreadBursts[i].FirstMessageId);
                    }
                }

                if (softViolationCount >= thresholds.OldThreadSoftViolationMinCount)
                {
                    softHit = true;
                    evidenceMessages.AddRange(softEvidence);
                }
            }

            if (immediateHit || softHit)
            {
                matchedRules.Add(ModerationRuleKind.OpOldThreadCooldown);
                involvedThreads.Add(current.ThreadId);
                evidenceMessages.Add(prev.FirstMessageId);
                evidenceMessages.Add(curr.FirstMessageId);

                var gapSeconds = Math.Max(0, (int)Math.Round((curr.FirstAt - prev.LastAt).TotalSeconds));
                var gapText = gapMinutes < 10
                    ? $"{gapSeconds / 60} 分 {gapSeconds % 60} 秒"
                    : $"{(int)Math.Round(gapMinutes)} 分钟";

                summaries.Add(immediateHit
                    ? $"OP 老帖单帖冷却违规：距上次纯自顶仅 {gapText}（立即触发线 {thresholds.OldThreadImmediateCooldownMinutes} 分钟，常规间隔 2 小时）"
                    : $"OP 老帖单帖多次踩线：24 小时内累计 {softViolationCount} 次间隔不足 {thresholds.OldThreadSoftCooldownMinutes} 分钟（本次间隔 {gapText}）");
            }
        }

        // 2. 老帖同大分区多作品双滑窗 A/B 节奏（仅当 24h 内涉事去重老帖 ≥ 2 时生效）
        EvaluateOpOldMultiThreadRhythm(
            current, currentThreadMeta, thresholds, recentUserMsgs, windowCutoff, otherExemptGap,
            matchedRules, involvedThreads, evidenceMessages, summaries);
    }

    private void EvaluateOpOldMultiThreadRhythm(
        CachedForumMessage current,
        CachedThreadMeta currentThreadMeta,
        RuleThresholds thresholds,
        IReadOnlyList<CachedForumMessage> recentUserMsgs,
        DateTimeOffset windowCutoff,
        TimeSpan otherExemptGap,
        List<ModerationRuleKind> matchedRules,
        HashSet<ulong> involvedThreads,
        List<ulong> evidenceMessages,
        List<string> summaries)
    {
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
        var oldThreadsInCategory = ownedMetas
            .Where(x => IsSameBumpCategory(x.Meta, currentThreadMeta, currentCategoryId, forumCategoryMap)
                        && !IsNewThread(x.Meta, current.CreatedAt, thresholds.NewThreadMaxAgeDays))
            .Select(x => x.ThreadId)
            .ToList();

        var allOldBursts = new List<LowInfoBurst>();
        foreach (var tid in oldThreadsInCategory)
        {
            allOldBursts.AddRange(
                ExtractSingleThreadBumpBursts(current.GuildId, tid, current.AuthorId, windowCutoff, current.CreatedAt, otherExemptGap, thresholds.BurstMergeMinutes));
        }

        if (allOldBursts.Select(b => b.ThreadId).Distinct().Count() < 2)
        {
            return;
        }

        allOldBursts.Sort(static (a, b) =>
        {
            var cmp = a.FirstAt.CompareTo(b.FirstAt);
            return cmp != 0 ? cmp : a.FirstMessageId.CompareTo(b.FirstMessageId);
        });

        var winA = TimeSpan.FromMinutes(thresholds.OldMultiRhythmAWindowMinutes);
        var winB = TimeSpan.FromMinutes(thresholds.OldMultiRhythmBWindowMinutes);

        var maxA = ComputeMaxRollingCount(allOldBursts, winA);
        var maxB = ComputeMaxRollingCount(allOldBursts, winB);

        var satisfiesA = maxA <= thresholds.OldMultiRhythmAMaxBumps;
        var satisfiesB = maxB <= thresholds.OldMultiRhythmBMaxBumps;
        if (satisfiesA || satisfiesB)
        {
            return;
        }

        // 确保由当前违规操作所在的超标滑窗触发，而非历史违规残留导致后续合法单帖操作反复报警。
        var currWinA = allOldBursts.Where(b => b.FirstAt >= current.CreatedAt - winA && b.FirstAt <= current.CreatedAt).ToList();
        var currWinB = allOldBursts.Where(b => b.FirstAt >= current.CreatedAt - winB && b.FirstAt <= current.CreatedAt).ToList();
        if (currWinA.Count <= thresholds.OldMultiRhythmAMaxBumps && currWinB.Count <= thresholds.OldMultiRhythmBMaxBumps)
        {
            return;
        }

        var evidenceBursts = currWinB.Count > thresholds.OldMultiRhythmBMaxBumps
            ? currWinB
            : (currWinA.Count > thresholds.OldMultiRhythmAMaxBumps ? currWinA : allOldBursts);
        var threadCount = evidenceBursts.Select(b => b.ThreadId).Distinct().Count();

        matchedRules.Add(ModerationRuleKind.OpOldMultiThreadRhythm);
        foreach (var b in evidenceBursts)
        {
            involvedThreads.Add(b.ThreadId);
            evidenceMessages.Add(b.FirstMessageId);
        }

        summaries.Add(
            $"OP 老帖多作品 A/B 节奏超限：同一大分区 {thresholds.OldMultiRhythmAWindowMinutes} 分钟窗口峰值 {maxA} 次（A 上限 {thresholds.OldMultiRhythmAMaxBumps}），{thresholds.OldMultiRhythmBWindowMinutes} 分钟窗口峰值 {maxB} 次（B 上限 {thresholds.OldMultiRhythmBMaxBumps}），当前窗口涉及 {threadCount} 篇老帖");
    }

    private void EvaluateNonOpRules(
        CachedForumMessage current,
        RuleThresholds thresholds,
        IReadOnlyList<CachedForumMessage> recentUserMsgs,
        List<ModerationRuleKind> matchedRules,
        HashSet<ulong> involvedThreads,
        List<ulong> evidenceMessages,
        List<string> summaries)
    {
        // 规则 二.1：单帖超频顶帖（不区分新老帖，与 OP 新帖对齐：按 burst 合并、紧邻他人回复豁免、1h/24h 窗口累计；已删消息仍计入）
        var windowCutoff = current.CreatedAt - TimeSpan.FromHours(24);
        var otherExemptGap = TimeSpan.FromMinutes(thresholds.OpOtherReplyExemptMinutes);
        var bursts = ExtractSingleThreadBumpBursts(
            current.GuildId, current.ThreadId, current.AuthorId, windowCutoff, current.CreatedAt, otherExemptGap, thresholds.BurstMergeMinutes);
        var currentBurst = bursts.FirstOrDefault(b => b.MessageIds.Contains(current.MessageId));

        // 仅在新 burst 开启时评估单帖频率，避免同一 burst 内的后续拆分发言重复触发；切勿 return，需继续评估跨贴扫版。
        if (currentBurst.FirstMessageId != 0 && currentBurst.FirstMessageId == current.MessageId)
        {
            var hourCutoff = current.CreatedAt - TimeSpan.FromHours(1);
            var hourBursts = bursts.Where(b => b.FirstAt >= hourCutoff).ToList();
            var exceedHour = hourBursts.Count > thresholds.NonOpSingleThreadMaxPerHour;
            var exceedDay = bursts.Count > thresholds.NonOpSingleThreadMaxPerDay;

            if (exceedHour || exceedDay)
            {
                matchedRules.Add(ModerationRuleKind.NonOpSingleThreadFreq);
                involvedThreads.Add(current.ThreadId);
                var chosen = exceedDay ? bursts : hourBursts;
                evidenceMessages.AddRange(chosen.Select(b => b.FirstMessageId));

                var detail = exceedHour && exceedDay
                    ? $"1 小时内 {hourBursts.Count} 次（上限 {thresholds.NonOpSingleThreadMaxPerHour}），24 小时内 {bursts.Count} 次（上限 {thresholds.NonOpSingleThreadMaxPerDay}）"
                    : exceedHour
                        ? $"1 小时内纯顶帖 {hourBursts.Count} 次（上限 ≤ {thresholds.NonOpSingleThreadMaxPerHour} 次）"
                        : $"24 小时内纯顶帖 {bursts.Count} 次（上限 ≤ {thresholds.NonOpSingleThreadMaxPerDay} 次）";
                summaries.Add($"非 OP 单帖超频顶帖：{detail}");
            }
        }

        // 规则 二.2：跨贴防扫版（10 分钟内在 ≥ 16 个不同非 OP 帖子发送低信息量消息）
        var sweepCutoff = current.CreatedAt - TimeSpan.FromMinutes(thresholds.CrossThreadWindowMinutes);
        var nonOpLowMsgs = new List<CachedForumMessage>();
        var distinctThreads = new HashSet<ulong>();

        foreach (var msg in recentUserMsgs)
        {
            if (msg.CreatedAt < sweepCutoff
                || msg.CreatedAt > current.CreatedAt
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
            summaries.Add($"非 OP 跨贴扫版：{thresholds.CrossThreadWindowMinutes} 分钟内跨 {distinctThreads.Count} 个不同帖子发送低信息量消息");
        }
    }

    private void EvaluateScriptRulesOnMessage(
        CachedForumMessage current,
        RuleThresholds thresholds,
        IReadOnlyList<CachedForumMessage> recentUserMsgs,
        List<ModerationRuleKind> matchedRules,
        HashSet<ulong> involvedThreads,
        List<ulong> evidenceMessages,
        List<string> summaries)
    {
        var currentThreadMsgs = recentUserMsgs.Where(m => m.ThreadId == current.ThreadId).ToList();
        var currentThreadBursts = ScriptPatternDetector.GroupIntoBursts(
            currentThreadMsgs.Where(m => m.MessageId != m.ThreadId && !m.IsExemptAuthor && m.IsEffectiveLowInfo && !m.IsReplyToOther)
                .OrderBy(m => m.CreatedAt)
                .ThenBy(m => m.MessageId),
            thresholds.BurstMergeMinutes);
        var currentBurstFirstId = currentThreadBursts
            .LastOrDefault(b => b.MessageIds.Contains(current.MessageId))
            .FirstMessageId;

        if (currentBurstFirstId == 0)
        {
            return;
        }

        var periodicMatches = ScriptPatternDetector.ComputePeriodicIntervalMatches(
            recentUserMsgs,
            tid => _cache.GetThreadMeta(current.GuildId, tid),
            thresholds.BurstMergeMinutes);
        var highPeriodic = periodicMatches.FirstOrDefault(p =>
            p.HighlyRegular
            && p.ThreadId == current.ThreadId
            && p.EndsWithMessageId == currentBurstFirstId);

        var cycleMatches = ScriptPatternDetector.ComputeFixedOrderCycleMatches(
            recentUserMsgs,
            thresholds.BurstMergeMinutes);
        var highCycle = cycleMatches.FirstOrDefault(c =>
            c.Strength == "High"
            && c.EndsWithMessageId == currentBurstFirstId);

        if (highPeriodic is null && highCycle is null)
        {
            return;
        }

        matchedRules.Add(ModerationRuleKind.ScriptPatternSuspected);

        if (highPeriodic is not null)
        {
            involvedThreads.Add(highPeriodic.ThreadId);
            evidenceMessages.AddRange(highPeriodic.EvidenceMessageIds);
            var intervalsText = string.Join(", ", highPeriodic.IntervalSeconds.Select(s => $"{s}s"));
            summaries.Add($"疑似定时脚本：单帖连续 {highPeriodic.MessageCount} 次低信息量发言高度等距 [{intervalsText}]（极差 {highPeriodic.SpreadSeconds}s）");
        }

        if (highCycle is not null)
        {
            foreach (var tid in highCycle.InvolvedThreadIds)
            {
                involvedThreads.Add(tid);
            }

            evidenceMessages.AddRange(highCycle.EvidenceMessageIds);
            summaries.Add($"疑似多帖轮巡脚本：固定顺序连续 {highCycle.Rounds} 轮交替顶起 {highCycle.CycleLength} 个帖子且轮次间隔规律");
        }
    }

    private List<LowInfoBurst> ExtractSingleThreadBumpBursts(
        ulong guildId,
        ulong threadId,
        ulong authorId,
        DateTimeOffset windowCutoff,
        DateTimeOffset upperBound,
        TimeSpan otherExemptGap,
        int burstMergeMinutes)
    {
        var threadMessages = _cache.GetThreadMessages(guildId, threadId);
        var qualifying = new List<CachedForumMessage>();

        for (var i = 0; i < threadMessages.Count; i++)
        {
            var msg = threadMessages[i];
            if (msg.CreatedAt < windowCutoff || msg.CreatedAt > upperBound)
            {
                continue;
            }

            if (msg.AuthorId != authorId
                || msg.MessageId == msg.ThreadId
                || msg.IsExemptAuthor
                || !msg.IsEffectiveLowInfo
                || msg.IsReplyToOther)
            {
                continue;
            }

            // 紧邻前一条是他人发言且距今 ≤ 豁免窗口时视为对话豁免。
            if (i > 0)
            {
                var prev = threadMessages[i - 1];
                if (prev.AuthorId != authorId && (msg.CreatedAt - prev.CreatedAt) <= otherExemptGap)
                {
                    continue;
                }
            }

            qualifying.Add(msg);
        }

        return ScriptPatternDetector.GroupIntoBursts(qualifying, burstMergeMinutes);
    }

    private static int ComputeMaxRollingCount(IReadOnlyList<LowInfoBurst> sortedBursts, TimeSpan window)
    {
        var max = 0;
        var left = 0;
        for (var right = 0; right < sortedBursts.Count; right++)
        {
            while (left < right && sortedBursts[right].FirstAt - sortedBursts[left].FirstAt > window)
            {
                left++;
            }

            var count = right - left + 1;
            if (count > max)
            {
                max = count;
            }
        }

        return max;
    }

    private bool AreAllThreadsOwnedBy(ulong guildId, ulong userId, IEnumerable<ulong> threadIds)
    {
        var any = false;
        foreach (var tid in threadIds)
        {
            any = true;
            var meta = _cache.GetThreadMeta(guildId, tid);
            if (meta is null || meta.OwnerId != userId)
            {
                return false;
            }
        }

        return any;
    }

    private static bool IsNewThread(CachedThreadMeta meta, DateTimeOffset now, int maxAgeDays)
    {
        var createdAt = meta.GetEffectiveCreatedAt();
        if (createdAt == DateTimeOffset.MinValue)
        {
            // 未知创建时间的异常老数据按老帖处理，避免被误豁免。
            return false;
        }

        return (now - createdAt) <= TimeSpan.FromDays(maxAgeDays);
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
            return metaCategoryId == currentCategoryId;
        }

        return metaCategoryId == 0 && meta.ForumChannelId == currentMeta.ForumChannelId;
    }
}
