using Lunarium.Bot.PgSqlMonitor.Probing;
using Lunarium.Common.Collections;

namespace Lunarium.Bot.PgSqlMonitor.Monitoring;

/// <summary>单次差分计算后的 PG 性能采样。</summary>
public sealed record PgCoreSample(
    PgCoreRawSample Raw,
    double ConnectionUsagePercent,
    double? Tps,
    double? RollbackPercent,
    double? CacheHitPercent,
    double? TempMbPerMin,
    double? WalMbPerMin,
    double? RequestedCheckpointPercent,
    long DeadlockDelta,
    bool CounterResetDetected)
{
    public DateTimeOffset SampledAt => Raw.SampledAt;
}

/// <summary>5 格时间轴桶结果（顺序为 <c>[60m][45m][30m][15m][now]</c>）。</summary>
public sealed record PgTimelineBuckets(double?[] Buckets, double? Current, double? Peak1h);

/// <summary>供面板渲染与告警评估消费的 60 分钟聚合快照。</summary>
public sealed record PgMetricsSnapshot(
    PgCoreSample? Latest,
    int SampleCount,
    int BufferCapacity,
    PgTimelineBuckets TpsTimeline,
    PgTimelineBuckets CacheHitTimeline,
    PgTimelineBuckets RttTimeline,
    PgTimelineBuckets ConnectionUsageTimeline);

/// <summary>PostgreSQL 60 分钟环形缓冲与安全差分引擎（自动识别 PG 重启或 <c>pg_stat_reset</c> 导致的计数器回退）。</summary>
public sealed class PgMetricsEngine
{
    public const int DefaultBufferCapacity = 60;
    public const int BucketCount = 5;
    public const int BucketWindowMinutes = 15;

    private readonly Lock _lock = new();
    private readonly RingBuffer<PgCoreSample> _samples = new(DefaultBufferCapacity);
    private PgCoreRawSample? _previousRaw;

    public PgCoreSample Ingest(PgCoreRawSample current)
    {
        ArgumentNullException.ThrowIfNull(current);

        var connPct = current.MaxConnections > 0
            ? Math.Clamp(current.TotalConnections * 100.0 / current.MaxConnections, 0.0, 100.0)
            : 0.0;

        PgCoreSample sample;
        lock (_lock)
        {
            var prev = _previousRaw;
            _previousRaw = current;

            if (prev is null)
            {
                sample = new PgCoreSample(
                    Raw: current,
                    ConnectionUsagePercent: connPct,
                    Tps: null,
                    RollbackPercent: null,
                    CacheHitPercent: ComputeCumulativeCacheHit(current.BlksHit, current.BlksRead),
                    TempMbPerMin: null,
                    WalMbPerMin: null,
                    RequestedCheckpointPercent: null,
                    DeadlockDelta: 0,
                    CounterResetDetected: false);
            }
            else
            {
                var elapsedSec = (current.SampledAt - prev.SampledAt).TotalSeconds;
                var restarted = prev.PostMasterStartTime is { } prevStart
                    && current.PostMasterStartTime is { } currStart
                    && currStart != prevStart;
                var counterRegressed = current.XactCommit < prev.XactCommit
                    || current.XactRollback < prev.XactRollback
                    || current.BlksRead < prev.BlksRead
                    || current.BlksHit < prev.BlksHit
                    || current.TempBytes < prev.TempBytes
                    || current.Deadlocks < prev.Deadlocks;

                if (restarted || counterRegressed || elapsedSec <= 0.1)
                {
                    sample = new PgCoreSample(
                        Raw: current,
                        ConnectionUsagePercent: connPct,
                        Tps: null,
                        RollbackPercent: null,
                        CacheHitPercent: ComputeCumulativeCacheHit(current.BlksHit, current.BlksRead),
                        TempMbPerMin: null,
                        WalMbPerMin: null,
                        RequestedCheckpointPercent: null,
                        DeadlockDelta: 0,
                        CounterResetDetected: restarted || counterRegressed);
                }
                else
                {
                    var dCommit = current.XactCommit - prev.XactCommit;
                    var dRollback = current.XactRollback - prev.XactRollback;
                    var dTotalTx = dCommit + dRollback;
                    var dRead = current.BlksRead - prev.BlksRead;
                    var dHit = current.BlksHit - prev.BlksHit;
                    var dTempBytes = current.TempBytes - prev.TempBytes;
                    var dDeadlocks = current.Deadlocks - prev.Deadlocks;

                    var tps = dTotalTx / elapsedSec;
                    var rollbackPct = dTotalTx > 0 ? dRollback * 100.0 / dTotalTx : 0.0;
                    var cacheHitPct = (dHit + dRead) > 0
                        ? dHit * 100.0 / (dHit + dRead)
                        : ComputeCumulativeCacheHit(current.BlksHit, current.BlksRead);
                    var tempMbPerMin = (dTempBytes / (1024.0 * 1024.0)) / (elapsedSec / 60.0);

                    double? walMbPerMin = null;
                    if (current.WalBytes is { } currWal && prev.WalBytes is { } prevWal && currWal >= prevWal)
                    {
                        walMbPerMin = ((currWal - prevWal) / (1024.0 * 1024.0)) / (elapsedSec / 60.0);
                    }

                    double? reqCpPct = null;
                    if (current.CheckpointsTimed is { } ct && prev.CheckpointsTimed is { } pt
                        && current.CheckpointsRequested is { } cr && prev.CheckpointsRequested is { } pr
                        && ct >= pt && cr >= pr)
                    {
                        var dTimed = ct - pt;
                        var dReq = cr - pr;
                        var totalCp = dTimed + dReq;
                        if (totalCp > 0)
                        {
                            reqCpPct = dReq * 100.0 / totalCp;
                        }
                    }

                    sample = new PgCoreSample(
                        Raw: current,
                        ConnectionUsagePercent: connPct,
                        Tps: tps,
                        RollbackPercent: rollbackPct,
                        CacheHitPercent: cacheHitPct,
                        TempMbPerMin: tempMbPerMin,
                        WalMbPerMin: walMbPerMin,
                        RequestedCheckpointPercent: reqCpPct,
                        DeadlockDelta: dDeadlocks,
                        CounterResetDetected: false);
                }
            }

            _samples.Push(sample);
        }

        return sample;
    }

    public PgMetricsSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            var all = _samples.PeekNewest(_samples.Count);
            if (all.Length == 0)
            {
                var empty = new PgTimelineBuckets(new double?[BucketCount], null, null);
                return new PgMetricsSnapshot(null, 0, DefaultBufferCapacity, empty, empty, empty, empty);
            }

            var latest = all[0];
            var now = latest.SampledAt;

            return new PgMetricsSnapshot(
                Latest: latest,
                SampleCount: all.Length,
                BufferCapacity: DefaultBufferCapacity,
                TpsTimeline: BuildBuckets(all, now, s => s.Tps, takeMax: false),
                CacheHitTimeline: BuildBuckets(all, now, s => s.CacheHitPercent, takeMax: false),
                RttTimeline: BuildBuckets(all, now, s => s.Raw.RttMs, takeMax: true),
                ConnectionUsageTimeline: BuildBuckets(all, now, s => s.ConnectionUsagePercent, takeMax: true));
        }
    }

    private static double? ComputeCumulativeCacheHit(long hit, long read) =>
        (hit + read) > 0 ? hit * 100.0 / (hit + read) : null;

    private static PgTimelineBuckets BuildBuckets(
        PgCoreSample[] newestFirst,
        DateTimeOffset now,
        Func<PgCoreSample, double?> selector,
        bool takeMax)
    {
        var buckets = new double?[BucketCount];
        var current = selector(newestFirst[0]);
        buckets[^1] = current;

        double? peak = null;
        var oneHourAgo = now.AddMinutes(-DefaultBufferCapacity);

        for (var i = 0; i < newestFirst.Length; i++)
        {
            var s = newestFirst[i];
            if (s.SampledAt < oneHourAgo)
            {
                continue;
            }

            if (selector(s) is { } val && double.IsFinite(val))
            {
                peak = peak is null ? val : Math.Max(peak.Value, val);
            }
        }

        // 前 4 个桶：从左到右对应 [60..45m), [45..30m), [30..15m), [15..0m)
        for (var b = 0; b < BucketCount - 1; b++)
        {
            var bucketStart = now.AddMinutes(-(BucketCount - 1 - b) * BucketWindowMinutes);
            var bucketEnd = bucketStart.AddMinutes(BucketWindowMinutes);

            double sum = 0;
            double max = double.MinValue;
            var count = 0;

            foreach (var sample in newestFirst)
            {
                if (sample.SampledAt < bucketStart || sample.SampledAt >= bucketEnd)
                {
                    continue;
                }

                if (selector(sample) is { } val && double.IsFinite(val))
                {
                    sum += val;
                    if (val > max)
                    {
                        max = val;
                    }

                    count++;
                }
            }

            if (count > 0)
            {
                buckets[b] = takeMax ? max : sum / count;
            }
        }

        return new PgTimelineBuckets(buckets, current, peak);
    }
}
