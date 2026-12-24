using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;

namespace Lunarium.Bot.Moderation.Detection;

/// <summary>单帖 2 分钟连发合并后的低信息量顶帖事件。</summary>
internal readonly record struct LowInfoBurst(
    ulong ThreadId,
    ulong FirstMessageId,
    DateTimeOffset FirstAt,
    DateTimeOffset LastAt,
    IReadOnlyList<ulong> MessageIds);

/// <summary>单帖等间隔周期节律命中结果（规则引擎与 AI 工具共用）。</summary>
internal sealed record PeriodicIntervalMatch(
    ulong ThreadId,
    ulong ThreadOwnerId,
    int MessageCount,
    IReadOnlyList<int> IntervalSeconds,
    int SpreadSeconds,
    bool HighlyRegular,
    IReadOnlyList<ulong> EvidenceMessageIds,
    ulong EndsWithMessageId);

/// <summary>固定延时短删命中结果（规则引擎与 AI 工具共用）。</summary>
internal sealed record FixedDelayDeleteMatch(
    string Kind,
    string Strength,
    int TotalShortDeletes,
    int InBandCount,
    int BandMinSeconds,
    int BandMaxSeconds,
    IReadOnlyList<int> SampleLives,
    IReadOnlyList<ulong> InvolvedThreadIds,
    IReadOnlyList<ulong> EvidenceMessageIds);

/// <summary>固定顺序多帖连续循环命中结果（规则引擎与 AI 工具共用）。</summary>
internal sealed record FixedOrderCycleMatch(
    string Strength,
    int CycleLength,
    int Rounds,
    bool RegularTiming,
    IReadOnlyList<ulong> CycleThreadIds,
    IReadOnlyList<ulong> InvolvedThreadIds,
    IReadOnlyList<ulong> EvidenceMessageIds,
    ulong EndsWithMessageId);

/// <summary>
/// 确定性脚本顶帖特征检测器（<see cref="RuleDetectionEngine"/> 与 <see cref="ModerationTriageTools"/> 共用，确保口径一致）。
/// </summary>
internal static class ScriptPatternDetector
{
    public const int ShortDeleteMaxSeconds = 10;

    /// <summary>按同帖首条锚定 <paramref name="burstMergeMinutes"/> 合并连续低信息量事件。</summary>
    public static List<LowInfoBurst> GroupIntoBursts(
        IEnumerable<CachedForumMessage> orderedMessages,
        int burstMergeMinutes)
    {
        var mergeWindow = TimeSpan.FromMinutes(Math.Max(1, burstMergeMinutes));
        var bursts = new List<LowInfoBurst>();

        DateTimeOffset? currentStart = null;
        DateTimeOffset currentEnd = default;
        ulong currentThreadId = 0;
        ulong currentFirstMsgId = 0;
        List<ulong>? currentIds = null;

        foreach (var msg in orderedMessages)
        {
            if (currentIds is null
                || msg.ThreadId != currentThreadId
                || (msg.CreatedAt - currentStart!.Value) > mergeWindow)
            {
                if (currentIds is not null)
                {
                    bursts.Add(new LowInfoBurst(currentThreadId, currentFirstMsgId, currentStart!.Value, currentEnd, currentIds));
                }

                currentThreadId = msg.ThreadId;
                currentFirstMsgId = msg.MessageId;
                currentStart = msg.CreatedAt;
                currentEnd = msg.CreatedAt;
                currentIds = [msg.MessageId];
            }
            else
            {
                currentEnd = msg.CreatedAt;
                currentIds.Add(msg.MessageId);
            }
        }

        if (currentIds is not null)
        {
            bursts.Add(new LowInfoBurst(currentThreadId, currentFirstMsgId, currentStart!.Value, currentEnd, currentIds));
        }

        return bursts;
    }

    /// <summary>
    /// 扫描单帖 2m burst 去重后的低信息量序列中的连续规律子段（避免早先手动发言拉大极差漏抓后续定时脚本）。
    /// </summary>
    public static IReadOnlyList<PeriodicIntervalMatch> ComputePeriodicIntervalMatches(
        IReadOnlyList<CachedForumMessage> messages,
        Func<ulong, CachedThreadMeta?> getMeta,
        int burstMergeMinutes = 2)
    {
        var results = new List<PeriodicIntervalMatch>();

        foreach (var group in messages
                     .Where(IsCandidateLowInfo)
                     .GroupBy(m => m.ThreadId))
        {
            var ordered = group.OrderBy(m => m.CreatedAt).ThenBy(m => m.MessageId).ToList();
            var bursts = GroupIntoBursts(ordered, burstMergeMinutes);
            if (bursts.Count < 4)
            {
                continue;
            }

            var match = FindBestPeriodicSubsequence(bursts, requireHighlyRegular: true)
                        ?? FindBestPeriodicSubsequence(bursts, requireHighlyRegular: false);
            if (match is null)
            {
                continue;
            }

            results.Add(match with
            {
                ThreadOwnerId = getMeta(group.Key)?.OwnerId ?? 0,
            });
        }

        return results;
    }

    /// <summary>
    /// 扫描 24h 内 ≤ 10s 的短删分布：仅 <see cref="DeleteActorKind.Self"/> 且达 5 次集中可判 High；
    /// <see cref="DeleteActorKind.Unknown"/> 最高 Medium；<see cref="DeleteActorKind.Moderator"/> 完全排除。
    /// </summary>
    public static IReadOnlyList<FixedDelayDeleteMatch> ComputeFixedDelayDeleteMatches(
        IReadOnlyList<CachedForumMessage> messages)
    {
        var selfDeletes = new List<(CachedForumMessage Msg, int LifeSeconds)>();
        var unknownDeletes = new List<(CachedForumMessage Msg, int LifeSeconds)>();

        foreach (var msg in messages.Where(IsCandidateLowInfo).OrderBy(m => m.CreatedAt))
        {
            if (msg.DeletedAt is not { } delAt)
            {
                continue;
            }

            var life = Math.Max(0, (int)Math.Round((delAt - msg.CreatedAt).TotalSeconds));
            if (life > ShortDeleteMaxSeconds)
            {
                continue;
            }

            switch (msg.DeleteActorKind)
            {
                case DeleteActorKind.Self:
                    selfDeletes.Add((msg, life));
                    break;
                case DeleteActorKind.Unknown:
                    unknownDeletes.Add((msg, life));
                    break;
                case DeleteActorKind.Moderator:
                    break;
            }
        }

        var matches = new List<FixedDelayDeleteMatch>(2);

        if (TryBuildDeleteMatch("FixedDelaySelfDelete", selfDeletes, allowHigh: true, out var selfMatch))
        {
            matches.Add(selfMatch);
        }

        if (TryBuildDeleteMatch("FixedDelayUnknownDelete", unknownDeletes, allowHigh: false, out var unknownMatch))
        {
            matches.Add(unknownMatch);
        }

        return matches;
    }

    /// <summary>
    /// 扫描固定顺序多帖连续循环（2 帖 ≥ 4 轮，3~4 帖 ≥ 3 轮；轮次起始时间规律才判 High）。
    /// </summary>
    public static IReadOnlyList<FixedOrderCycleMatch> ComputeFixedOrderCycleMatches(
        IReadOnlyList<CachedForumMessage> messages,
        int burstMergeMinutes = 2)
    {
        var ordered = messages
            .Where(IsCandidateLowInfo)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.MessageId)
            .ToList();
        var bursts = GroupIntoBursts(ordered, burstMergeMinutes);
        if (bursts.Count < 8)
        {
            return [];
        }

        var results = new List<FixedOrderCycleMatch>();
        var found = false;

        foreach (var cycleLen in new[] { 4, 3, 2 })
        {
            var minRounds = cycleLen == 2 ? 4 : 3;
            if (found || bursts.Count < cycleLen * minRounds)
            {
                continue;
            }

            for (var start = 0; start <= bursts.Count - cycleLen * minRounds; start++)
            {
                var block = new ulong[cycleLen];
                var distinctCheck = new HashSet<ulong>(cycleLen);
                var allDistinct = true;
                for (var i = 0; i < cycleLen; i++)
                {
                    block[i] = bursts[start + i].ThreadId;
                    if (!distinctCheck.Add(block[i]))
                    {
                        allDistinct = false;
                        break;
                    }
                }

                if (!allDistinct)
                {
                    continue;
                }

                var rounds = 1;
                while (start + (rounds + 1) * cycleLen <= bursts.Count)
                {
                    var offset = start + rounds * cycleLen;
                    var matchesRound = true;
                    for (var j = 0; j < cycleLen; j++)
                    {
                        if (bursts[offset + j].ThreadId != block[j])
                        {
                            matchesRound = false;
                            break;
                        }
                    }

                    if (!matchesRound)
                    {
                        break;
                    }

                    rounds++;
                }

                if (rounds < minRounds)
                {
                    continue;
                }

                var totalBursts = rounds * cycleLen;
                var roundStartTimes = new List<DateTimeOffset>(rounds);
                for (var r = 0; r < rounds; r++)
                {
                    roundStartTimes.Add(bursts[start + r * cycleLen].FirstAt);
                }

                var regularTiming = AreRoundIntervalsRegular(roundStartTimes);
                var evidenceIds = bursts
                    .Skip(start)
                    .Take(totalBursts)
                    .Select(b => b.FirstMessageId)
                    .ToList();
                var lastBurst = bursts[start + totalBursts - 1];

                results.Add(new FixedOrderCycleMatch(
                    Strength: regularTiming ? "High" : "Medium",
                    CycleLength: cycleLen,
                    Rounds: rounds,
                    RegularTiming: regularTiming,
                    CycleThreadIds: block,
                    InvolvedThreadIds: block.Distinct().ToList(),
                    EvidenceMessageIds: evidenceIds,
                    EndsWithMessageId: lastBurst.FirstMessageId));
                found = true;
                break;
            }
        }

        return results;
    }

    public static IReadOnlyList<ToolScriptSignal> BuildToolScriptSignals(
        IReadOnlyList<PeriodicIntervalMatch> periodicMatches,
        IReadOnlyList<FixedDelayDeleteMatch> deleteMatches,
        IReadOnlyList<FixedOrderCycleMatch> cycleMatches)
    {
        var signals = new List<ToolScriptSignal>();

        foreach (var periodic in periodicMatches)
        {
            var intervalList = string.Join(", ", periodic.IntervalSeconds.Select(s => $"{s}s"));
            signals.Add(periodic.HighlyRegular
                ? new ToolScriptSignal(
                    Kind: "PeriodicSameThread",
                    Strength: "High",
                    Hint: $"强疑似定时脚本：帖 {periodic.ThreadId} 连续 {periodic.MessageCount} 次低信息量发言间隔高度等距 [{intervalList}]（极差 {periodic.SpreadSeconds}s），请结合消息内容核实并在反规避中重点标注。")
                : new ToolScriptSignal(
                    Kind: "PeriodicSameThread",
                    Strength: "Medium",
                    Hint: $"疑似周期性定时顶帖：帖 {periodic.ThreadId} 连续 {periodic.MessageCount} 次低信息量发言间隔接近 [{intervalList}]（极差 {periodic.SpreadSeconds}s），请结合上下文核实是否为定时操作。"));
        }

        foreach (var del in deleteMatches)
        {
            var sample = string.Join(", ", del.SampleLives.Select(s => $"{s}s"));
            if (del.Kind == "FixedDelaySelfDelete")
            {
                signals.Add(del.Strength == "High"
                    ? new ToolScriptSignal(
                        Kind: del.Kind,
                        Strength: "High",
                        Hint: $"强疑似自动秒删脚本或高度机械化操作：近 24h 内已确认自删的 {del.TotalShortDeletes} 次低信息量短删中有 {del.InBandCount} 次高度集中在 {del.BandMinSeconds}~{del.BandMaxSeconds}s 内删除（样本 [{sample}]），请结合上下文核实并在反规避中注明。")
                    : new ToolScriptSignal(
                        Kind: del.Kind,
                        Strength: "Medium",
                        Hint: $"疑似固定延时自动删消息：近 24h 内已确认自删的 {del.TotalShortDeletes} 次低信息量短删集中在 {del.BandMinSeconds}~{del.BandMaxSeconds}s 内（样本 [{sample}]），请结合内容与频次判断是否为自动脚本或人工整理版面。"));
            }
            else
            {
                signals.Add(new ToolScriptSignal(
                    Kind: del.Kind,
                    Strength: "Medium",
                    Hint: $"疑似快速删消息（删除者来源不明，无法确认是否管理员删消息）：近 24h 内 {del.TotalShortDeletes} 次低信息量短删中有 {del.InBandCount} 次集中在 {del.BandMinSeconds}~{del.BandMaxSeconds}s 内（样本 [{sample}]），请结合上下文谨慎判断，勿直接定性为自删脚本。"));
            }
        }

        foreach (var cycle in cycleMatches)
        {
            var chain = string.Join(" → ", cycle.CycleThreadIds);
            signals.Add(cycle.RegularTiming
                ? new ToolScriptSignal(
                    Kind: "FixedOrderThreadCycle",
                    Strength: "High",
                    Hint: $"强疑似多帖轮巡脚本或机械打卡：按完全相同顺序连续 {cycle.Rounds} 轮交替顶起 {cycle.CycleLength} 个帖子 [{chain}]，且轮次间隔规律，请结合消息内容核实自动化工具或跨号联动行为。")
                : new ToolScriptSignal(
                    Kind: "FixedOrderThreadCycle",
                    Strength: "Medium",
                    Hint: $"疑似固定顺序多帖循环：按相同顺序连续 {cycle.Rounds} 轮顶起 {cycle.CycleLength} 个帖子 [{chain}]，但轮次间隔不规律，可能为人工操作，请结合上下文谨慎判断。"));
        }

        return signals;
    }

    private static bool IsCandidateLowInfo(CachedForumMessage m) =>
        m.MessageId != m.ThreadId
        && !m.IsExemptAuthor
        && m.IsEffectiveLowInfo
        && !m.IsReplyToOther;

    private static PeriodicIntervalMatch? FindBestPeriodicSubsequence(
        IReadOnlyList<LowInfoBurst> bursts,
        bool requireHighlyRegular)
    {
        var minCount = requireHighlyRegular ? 5 : 4;
        if (bursts.Count < minCount)
        {
            return null;
        }

        var gaps = new int[bursts.Count - 1];
        for (var i = 1; i < bursts.Count; i++)
        {
            gaps[i - 1] = Math.Max(0, (int)Math.Round((bursts[i].FirstAt - bursts[i - 1].FirstAt).TotalSeconds));
        }

        // 先优先查找落在最新一条 burst 上的最长子段，再查找历史窗口内的最长子段。
        PeriodicIntervalMatch? bestTrailing = null;
        PeriodicIntervalMatch? bestAny = null;

        for (var end = bursts.Count - 1; end >= minCount - 1; end--)
        {
            if (bestTrailing is not null && end < bursts.Count - 1)
            {
                break;
            }

            var minGap = int.MaxValue;
            var maxGap = int.MinValue;
            double sumGap = 0;

            for (var start = end - 1; start >= 0; start--)
            {
                var gap = gaps[start];
                if (gap < minGap)
                {
                    minGap = gap;
                }

                if (gap > maxGap)
                {
                    maxGap = gap;
                }

                sumGap += gap;
                var count = end - start + 1;
                if (count < minCount)
                {
                    continue;
                }

                var spanSeconds = (bursts[end].FirstAt - bursts[start].FirstAt).TotalSeconds;
                var avg = sumGap / (count - 1);
                var spread = maxGap - minGap;

                var qualified = requireHighlyRegular
                    ? count >= 5 && spanSeconds >= 15 * 60 && minGap >= 60 && spread <= Math.Min(Math.Max(5.0, avg * 0.01), 15.0)
                    : count >= 4 && spanSeconds >= 10 * 60 && minGap >= 180 && spread <= Math.Min(Math.Max(10.0, avg * 0.03), 30.0);

                if (!qualified)
                {
                    // 单调性：随着 start 向前扩展，spread 只会变大、minGap 只会变小；超出容忍上限即可提前剪枝。
                    if (minGap < (requireHighlyRegular ? 60 : 180))
                    {
                        break;
                    }

                    continue;
                }

                var candidate = BuildPeriodicMatch(bursts, gaps, start, end, minGap, maxGap, requireHighlyRegular);
                if (end == bursts.Count - 1)
                {
                    if (bestTrailing is null || candidate.MessageCount > bestTrailing.MessageCount)
                    {
                        bestTrailing = candidate;
                    }
                }
                else if (bestAny is null || candidate.MessageCount > bestAny.MessageCount)
                {
                    bestAny = candidate;
                }
            }
        }

        return bestTrailing ?? bestAny;
    }

    private static PeriodicIntervalMatch BuildPeriodicMatch(
        IReadOnlyList<LowInfoBurst> bursts,
        IReadOnlyList<int> gaps,
        int start,
        int end,
        int minGap,
        int maxGap,
        bool highlyRegular)
    {
        var count = end - start + 1;
        var intervalList = new List<int>(Math.Min(12, count - 1));
        for (var i = start; i < end && intervalList.Count < 12; i++)
        {
            intervalList.Add(gaps[i]);
        }

        var evidenceIds = new List<ulong>(count);
        for (var i = start; i <= end; i++)
        {
            evidenceIds.Add(bursts[i].FirstMessageId);
        }

        return new PeriodicIntervalMatch(
            ThreadId: bursts[start].ThreadId,
            ThreadOwnerId: 0,
            MessageCount: count,
            IntervalSeconds: intervalList,
            SpreadSeconds: maxGap - minGap,
            HighlyRegular: highlyRegular,
            EvidenceMessageIds: evidenceIds,
            EndsWithMessageId: bursts[end].FirstMessageId);
    }

    private static bool TryBuildDeleteMatch(
        string kind,
        IReadOnlyList<(CachedForumMessage Msg, int LifeSeconds)> items,
        bool allowHigh,
        out FixedDelayDeleteMatch match)
    {
        match = null!;
        if (items.Count < 3)
        {
            return false;
        }

        var lives = items.Select(x => x.LifeSeconds).ToList();
        if (!TryFindConcentratedDeleteBand(lives, out var inBand, out var bandMin, out var bandMax))
        {
            return false;
        }

        var strength = allowHigh && inBand >= 5 ? "High" : "Medium";
        match = new FixedDelayDeleteMatch(
            Kind: kind,
            Strength: strength,
            TotalShortDeletes: items.Count,
            InBandCount: inBand,
            BandMinSeconds: bandMin,
            BandMaxSeconds: bandMax,
            SampleLives: lives.Take(10).ToList(),
            InvolvedThreadIds: items.Select(x => x.Msg.ThreadId).Distinct().ToList(),
            EvidenceMessageIds: items.Select(x => x.Msg.MessageId).ToList());
        return true;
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
}
