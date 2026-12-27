using System.Globalization;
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

/// <summary>固定延时短删命中结果（规则引擎与 AI 工具共用；毫秒精度）。</summary>
internal sealed record FixedDelayDeleteMatch(
    string Kind,
    string Strength,
    bool IsUltraFast,
    int TotalShortDeletes,
    int InBandCount,
    int BandMinMs,
    int BandMaxMs,
    int SpreadMs,
    double StdevMs,
    IReadOnlyList<int> SampleLivesMs,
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
    public const int ShortDeleteMaxMilliseconds = ShortDeleteMaxSeconds * 1000;
    public const int UltraFastDeleteMaxMilliseconds = 800;
    public const int UltraFastMinCount = 5;
    public const int FixedDelayHighMinCount = 6;
    public const int FixedDelayHighMaxSpreadMs = 350;
    public const double FixedDelayHighMaxStdevMs = 120.0;
    public const int FixedDelayMediumMinCount = 4;
    public const int FixedDelayMediumMaxSpreadMs = 450;
    public const double FixedDelayMediumMaxStdevMs = 150.0;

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
    /// 扫描 24h 内 ≤ 10s 的短删毫秒分布（双轨：≤ 800ms 超人类极速秒删 / 固定毫秒延时紧密簇）：
    /// 仅 <see cref="DeleteActorKind.Self"/> 可达 High；<see cref="DeleteActorKind.Unknown"/> 最高 Medium；<see cref="DeleteActorKind.Moderator"/> 完全排除。
    /// 本信号仅作卷宗辅助佐证，不单独触发立案。
    /// </summary>
    public static IReadOnlyList<FixedDelayDeleteMatch> ComputeFixedDelayDeleteMatches(
        IReadOnlyList<CachedForumMessage> messages)
    {
        var selfDeletes = new List<(CachedForumMessage Msg, int LifeMs)>();
        var unknownDeletes = new List<(CachedForumMessage Msg, int LifeMs)>();

        foreach (var msg in messages.Where(IsCandidateLowInfo).OrderBy(m => m.CreatedAt))
        {
            if (msg.DeletedAt is not { } delAt)
            {
                continue;
            }

            var lifeMs = (int)Math.Round((delAt - msg.CreatedAt).TotalMilliseconds);
            if (lifeMs < 0 || lifeMs > ShortDeleteMaxMilliseconds)
            {
                continue;
            }

            switch (msg.DeleteActorKind)
            {
                case DeleteActorKind.Self:
                    selfDeletes.Add((msg, lifeMs));
                    break;
                case DeleteActorKind.Unknown:
                    unknownDeletes.Add((msg, lifeMs));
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
    /// 扫描固定顺序多帖连续循环（2 帖 ≥ 5 轮，3~4 帖 ≥ 3 轮；轮次起始时间严规律才判 High）。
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
        if (bursts.Count < 9)
        {
            return [];
        }

        var results = new List<FixedOrderCycleMatch>();
        var found = false;

        foreach (var cycleLen in new[] { 4, 3, 2 })
        {
            var minRounds = cycleLen == 2 ? 5 : 3;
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
            var sample = string.Join(", ", del.SampleLivesMs.Select(FormatSecondsFromMs));
            var minText = FormatSecondsFromMs(del.BandMinMs);
            var maxText = FormatSecondsFromMs(del.BandMaxMs);
            var stdevText = del.StdevMs.ToString("0.0", CultureInfo.InvariantCulture);

            if (del.IsUltraFast)
            {
                signals.Add(del.Kind == "FixedDelaySelfDelete"
                    ? new ToolScriptSignal(
                        Kind: del.Kind,
                        Strength: del.Strength,
                        Hint: $"疑似 ≤ 0.80s 超人类极速自删（辅助佐证）：近 24h 内已确认自删的 {del.TotalShortDeletes} 次低信息量短删中有 {del.InBandCount} 次落在 {minText}~{maxText}（极差 {del.SpreadMs}ms，标准差 {stdevText}ms，样本 [{sample}]）；短删仅作辅助佐证，请结合发言节奏与上下文判断。")
                    : new ToolScriptSignal(
                        Kind: del.Kind,
                        Strength: "Medium",
                        Hint: $"疑似 ≤ 0.80s 极速删消息（删除者来源不明，无法确认是否管理员删消息）：近 24h 内 {del.TotalShortDeletes} 次低信息量短删中有 {del.InBandCount} 次落在 {minText}~{maxText}（极差 {del.SpreadMs}ms，标准差 {stdevText}ms，样本 [{sample}]），请结合上下文谨慎判断，勿直接定性为自删脚本。"));
            }
            else if (del.Kind == "FixedDelaySelfDelete")
            {
                signals.Add(del.Strength == "High"
                    ? new ToolScriptSignal(
                        Kind: del.Kind,
                        Strength: "High",
                        Hint: $"强紧密毫秒级固定延时自删簇（辅助佐证）：近 24h 内已确认自删的 {del.TotalShortDeletes} 次低信息量短删中有 {del.InBandCount} 次集中于 {minText}~{maxText}（簇宽 {del.SpreadMs}ms，标准差 {stdevText}ms，样本 [{sample}]）；短删仅作辅助佐证，须结合发言节奏与上下文判断，勿仅凭 2~4s 人类常见手速区间定性脚本。")
                    : new ToolScriptSignal(
                        Kind: del.Kind,
                        Strength: "Medium",
                        Hint: $"疑似固定毫秒延时自删簇（辅助佐证）：近 24h 内已确认自删的 {del.TotalShortDeletes} 次低信息量短删中有 {del.InBandCount} 次集中于 {minText}~{maxText}（簇宽 {del.SpreadMs}ms，标准差 {stdevText}ms，样本 [{sample}]）；短删仅作辅助佐证，须结合发言节奏与上下文判断，勿仅凭 2~4s 人类常见手速区间定性脚本。"));
            }
            else
            {
                signals.Add(new ToolScriptSignal(
                    Kind: del.Kind,
                    Strength: "Medium",
                    Hint: $"疑似固定毫秒延时删消息（删除者来源不明，无法确认是否管理员删消息）：近 24h 内 {del.TotalShortDeletes} 次低信息量短删中有 {del.InBandCount} 次集中于 {minText}~{maxText}（簇宽 {del.SpreadMs}ms，标准差 {stdevText}ms，样本 [{sample}]）；短删仅作辅助佐证，须结合发言节奏与上下文判断，勿仅凭 2~4s 人类常见手速区间定性脚本。"));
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
        IReadOnlyList<(CachedForumMessage Msg, int LifeMs)> items,
        bool allowHigh,
        out FixedDelayDeleteMatch match)
    {
        match = null!;
        if (items.Count == 0)
        {
            return false;
        }

        // 轨道 1：≤ 800ms 超人类极速秒删
        var ultraFast = items.Where(x => x.LifeMs <= UltraFastDeleteMaxMilliseconds).ToList();
        if (ultraFast.Count >= UltraFastMinCount)
        {
            var (minMs, maxMs, stdevMs) = ComputeRangeAndStdev(ultraFast);
            match = new FixedDelayDeleteMatch(
                Kind: kind,
                Strength: allowHigh ? "High" : "Medium",
                IsUltraFast: true,
                TotalShortDeletes: items.Count,
                InBandCount: ultraFast.Count,
                BandMinMs: minMs,
                BandMaxMs: maxMs,
                SpreadMs: maxMs - minMs,
                StdevMs: stdevMs,
                SampleLivesMs: ultraFast.Select(x => x.LifeMs).Take(10).ToList(),
                InvolvedThreadIds: ultraFast.Select(x => x.Msg.ThreadId).Distinct().ToList(),
                EvidenceMessageIds: ultraFast.Select(x => x.Msg.MessageId).ToList());
            return true;
        }

        // 轨道 2：固定毫秒延时紧密簇
        if (allowHigh
            && TryFindTightDeleteCluster(
                items,
                FixedDelayHighMinCount,
                FixedDelayHighMaxSpreadMs,
                FixedDelayHighMaxStdevMs,
                out var highCluster))
        {
            match = BuildClusterMatch(kind, "High", items.Count, highCluster);
            return true;
        }

        if (TryFindTightDeleteCluster(
                items,
                FixedDelayMediumMinCount,
                FixedDelayMediumMaxSpreadMs,
                FixedDelayMediumMaxStdevMs,
                out var mediumCluster))
        {
            match = BuildClusterMatch(kind, "Medium", items.Count, mediumCluster);
            return true;
        }

        return false;
    }

    private static FixedDelayDeleteMatch BuildClusterMatch(
        string kind,
        string strength,
        int totalShortDeletes,
        (IReadOnlyList<(CachedForumMessage Msg, int LifeMs)> Items, int MinMs, int MaxMs, double StdevMs) cluster) => new(
        Kind: kind,
        Strength: strength,
        IsUltraFast: false,
        TotalShortDeletes: totalShortDeletes,
        InBandCount: cluster.Items.Count,
        BandMinMs: cluster.MinMs,
        BandMaxMs: cluster.MaxMs,
        SpreadMs: cluster.MaxMs - cluster.MinMs,
        StdevMs: cluster.StdevMs,
        SampleLivesMs: cluster.Items.Select(x => x.LifeMs).Take(10).ToList(),
        InvolvedThreadIds: cluster.Items.Select(x => x.Msg.ThreadId).Distinct().ToList(),
        EvidenceMessageIds: cluster.Items.Select(x => x.Msg.MessageId).ToList());

    private static bool TryFindTightDeleteCluster(
        IReadOnlyList<(CachedForumMessage Msg, int LifeMs)> items,
        int minCount,
        int maxSpreadMs,
        double maxStdevMs,
        out (IReadOnlyList<(CachedForumMessage Msg, int LifeMs)> Items, int MinMs, int MaxMs, double StdevMs) bestCluster)
    {
        bestCluster = default;
        var total = items.Count;
        if (total < minCount)
        {
            return false;
        }

        var sorted = items.OrderBy(x => x.LifeMs).ToList();
        var found = false;
        var bestCount = 0;
        var bestSpread = int.MaxValue;
        var bestStdev = double.MaxValue;
        var bestLeft = 0;
        var bestRight = 0;

        for (var left = 0; left <= total - minCount; left++)
        {
            for (var right = left + minCount - 1; right < total; right++)
            {
                var spread = sorted[right].LifeMs - sorted[left].LifeMs;
                if (spread > maxSpreadMs)
                {
                    break;
                }

                var count = right - left + 1;
                if (count * 5 < total * 4)
                {
                    continue;
                }

                var stdev = ComputePopulationStdev(sorted, left, right);
                if (stdev > maxStdevMs)
                {
                    continue;
                }

                var isBetter = !found
                               || count > bestCount
                               || (count == bestCount && spread < bestSpread)
                               || (count == bestCount && spread == bestSpread && stdev < bestStdev);
                if (isBetter)
                {
                    found = true;
                    bestCount = count;
                    bestSpread = spread;
                    bestStdev = stdev;
                    bestLeft = left;
                    bestRight = right;
                }
            }
        }

        if (!found)
        {
            return false;
        }

        var clusterItems = sorted.GetRange(bestLeft, bestCount);
        bestCluster = (clusterItems, sorted[bestLeft].LifeMs, sorted[bestRight].LifeMs, bestStdev);
        return true;
    }

    private static (int MinMs, int MaxMs, double StdevMs) ComputeRangeAndStdev(
        IReadOnlyList<(CachedForumMessage Msg, int LifeMs)> items)
    {
        var minMs = int.MaxValue;
        var maxMs = int.MinValue;
        foreach (var item in items)
        {
            if (item.LifeMs < minMs)
            {
                minMs = item.LifeMs;
            }

            if (item.LifeMs > maxMs)
            {
                maxMs = item.LifeMs;
            }
        }

        return (minMs, maxMs, ComputePopulationStdev(items, 0, items.Count - 1));
    }

    private static double ComputePopulationStdev(
        IReadOnlyList<(CachedForumMessage Msg, int LifeMs)> items,
        int left,
        int right)
    {
        var count = right - left + 1;
        if (count <= 1)
        {
            return 0;
        }

        double sum = 0;
        for (var i = left; i <= right; i++)
        {
            sum += items[i].LifeMs;
        }

        var mean = sum / count;
        double sumSq = 0;
        for (var i = left; i <= right; i++)
        {
            var diff = items[i].LifeMs - mean;
            sumSq += diff * diff;
        }

        return Math.Sqrt(sumSq / count);
    }

    private static string FormatSecondsFromMs(int ms) =>
        (ms / 1000.0).ToString("F2", CultureInfo.InvariantCulture) + "s";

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
        return min >= 60 && spread <= Math.Min(Math.Max(15.0, avg * 0.015), 60.0);
    }
}
