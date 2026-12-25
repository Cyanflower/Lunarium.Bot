using System.Runtime.InteropServices;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Common.Collections;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.HostMetrics;

/// <summary>宿主机指标采样端口（便于单元测试注入确定性样本）。</summary>
internal interface IHostMetricsSampler
{
    SystemInfo ReadStaticInfo(string diskMountPath);
    CpuTicksSnapshot? ReadCpuTicks();
    LoadAvg? ReadLoadAvg();
    MemorySnapshot? ReadMemory();
    DiskSnapshot? ReadDisk(string mountPath);
    TimeSpan? ReadUptime();
}

internal sealed class LinuxHostMetricsSampler : IHostMetricsSampler
{
    public SystemInfo ReadStaticInfo(string diskMountPath)
    {
        var memory = ProcProbe.TryReadMemorySnapshot();
        var disk = ProcProbe.TryReadDiskSnapshot(diskMountPath);

        return new SystemInfo
        {
            OsVersion = ProcProbe.GetOsVersion(),
            KernelVersion = ProcProbe.GetKernelVersion(),
            DotNetVersion = RuntimeInformation.FrameworkDescription,
            HostName = Environment.MachineName,
            Cpu = ProcProbe.GetCpuModel(),
            CpuCount = Environment.ProcessorCount,
            MemTotalMb = memory?.MemTotalMb ?? 0,
            SwapTotalMb = memory?.SwapTotalMb ?? 0,
            DiskTotalMb = disk?.TotalMb ?? 0,
            DiskMountPath = string.IsNullOrWhiteSpace(diskMountPath) ? "/" : diskMountPath.Trim(),
        };
    }

    public CpuTicksSnapshot? ReadCpuTicks() => ProcProbe.TryReadCpuTicks();

    public LoadAvg? ReadLoadAvg() => ProcProbe.TryReadLoadAvg();

    public MemorySnapshot? ReadMemory() => ProcProbe.TryReadMemorySnapshot();

    public DiskSnapshot? ReadDisk(string mountPath) => ProcProbe.TryReadDiskSnapshot(mountPath);

    public TimeSpan? ReadUptime() => ProcProbe.TryReadSystemUptime();
}

/// <summary>
/// 宿主机动态指标采集与 60 分钟环形缓冲服务。
/// 周期采样（默认 60s）写入 <see cref="RingBuffer{T}"/>，并提供 5 格时间轴分桶快照。
/// </summary>
public sealed class HostMetricsService : IAsyncDisposable
{
    public const int DefaultBufferCapacity = 60;
    public const int DefaultBucketCount = 5;
    public const int DefaultBucketWindowMinutes = 15;

    private readonly ILogger _logger;
    private readonly IHostMetricsSampler _sampler;
    private readonly IDashboardNotifier _dashboardNotifier;
    private readonly MonitorOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly object _lifecycleLock = new();
    private readonly RingBuffer<SystemSample> _samples = new(DefaultBufferCapacity);

    private SystemInfo _staticInfo;
    private CpuTicksSnapshot? _previousCpuTicks;
    private TimeSpan? _lastUptime;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _disposed;

    internal HostMetricsService(
        ILogger logger,
        IHostMetricsSampler sampler,
        IDashboardNotifier dashboardNotifier,
        MonitorOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(sampler);
        ArgumentNullException.ThrowIfNull(dashboardNotifier);
        ArgumentNullException.ThrowIfNull(options);

        _logger = logger.ForContext("HostMetrics");
        _sampler = sampler;
        _dashboardNotifier = dashboardNotifier;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _staticInfo = _sampler.ReadStaticInfo(_options.DiskMountPath);
    }

    public SystemInfo StaticInfo => _staticInfo;

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _loopTask is not null)
            {
                return;
            }

            // 启动时先采集首帧基准样本（建立 CPU tick 基准）。
            SampleOnce();

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(token));
            _logger.Info("宿主机指标采集器已启动（间隔 {Interval}s）", _options.SystemSampleIntervalSeconds);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loopTask;

        lock (_lifecycleLock)
        {
            cts = _cts;
            loopTask = _loopTask;
            _cts = null;
            _loopTask = null;
        }

        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            if (loopTask is not null)
            {
                try
                {
                    await loopTask;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
        finally
        {
            cts.Dispose();
            _logger.Info("宿主机指标采集器已停止");
        }
    }

    /// <summary>执行一次采样并压入 60 分钟环形缓冲（首帧 CPU 利用率为 <see langword="null"/>）。</summary>
    public SystemSample SampleOnce()
    {
        var now = _timeProvider.GetUtcNow();
        var cpuTicks = _sampler.ReadCpuTicks();
        var loadAvg = _sampler.ReadLoadAvg();
        var memory = _sampler.ReadMemory();
        var disk = _sampler.ReadDisk(_options.DiskMountPath);
        var uptime = _sampler.ReadUptime();

        double? cpuPercent = null;
        SystemSample sample;

        lock (_lock)
        {
            if (cpuTicks is { } currentTicks)
            {
                if (_previousCpuTicks is { } prevTicks)
                {
                    cpuPercent = ProcProbe.ComputeCpuUsagePercent(prevTicks, currentTicks);
                }

                _previousCpuTicks = currentTicks;
            }

            if (_staticInfo.MemTotalMb == 0 && memory is { MemTotalMb: > 0 } m)
            {
                _staticInfo = _staticInfo with
                {
                    MemTotalMb = m.MemTotalMb,
                    SwapTotalMb = m.SwapTotalMb,
                };
            }

            if (_staticInfo.DiskTotalMb == 0 && disk is { TotalMb: > 0 } d)
            {
                _staticInfo = _staticInfo with { DiskTotalMb = d.TotalMb };
            }

            _lastUptime = uptime;
            sample = new SystemSample(now, cpuPercent, loadAvg, memory, disk);
            _samples.Push(sample);
        }

        _dashboardNotifier.MarkSystemDirty();
        return sample;
    }

    public HostMetricsSnapshot GetSnapshot(
        int bucketCount = DefaultBucketCount,
        int bucketWindowMinutes = DefaultBucketWindowMinutes)
    {
        var now = _timeProvider.GetUtcNow();
        SystemSample[] orderedSamples;
        SystemInfo staticInfo;
        TimeSpan? uptime;

        lock (_lock)
        {
            orderedSamples = _samples.PeekNewestOldestFirst(_samples.Count);
            staticInfo = _staticInfo;
            uptime = _lastUptime;
        }

        var latest = orderedSamples.Length > 0 ? orderedSamples[^1] : null;
        return new HostMetricsSnapshot(
            staticInfo,
            latest?.SampledAt,
            uptime,
            latest,
            orderedSamples.Length,
            BuildTimeline(orderedSamples, now, s => s.CpuUsagePercent, TimelineAggregationMode.Average, bucketCount, bucketWindowMinutes),
            BuildTimeline(orderedSamples, now, s => s.MemoryUsagePercent, TimelineAggregationMode.Max, bucketCount, bucketWindowMinutes),
            BuildTimeline(orderedSamples, now, s => s.SwapUsagePercent, TimelineAggregationMode.Max, bucketCount, bucketWindowMinutes),
            BuildTimeline(orderedSamples, now, s => s.DiskUsagePercent, TimelineAggregationMode.Max, bucketCount, bucketWindowMinutes));
    }

    /// <summary>
    /// 按 <c>[60m][45m][30m][15m][now]</c> 顺序构建时间轴桶。
    /// 最后一格固定取最新采样值，其余历史桶排除最新帧并按样本年龄分桶，空桶保持 <see langword="null"/>。
    /// </summary>
    internal static TimelineBuckets BuildTimeline(
        IReadOnlyList<SystemSample> samples,
        DateTimeOffset now,
        Func<SystemSample, double?> selector,
        TimelineAggregationMode mode,
        int bucketCount = DefaultBucketCount,
        int bucketWindowMinutes = DefaultBucketWindowMinutes)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentOutOfRangeException.ThrowIfLessThan(bucketCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(bucketWindowMinutes, 1);

        var buckets = new double?[bucketCount];
        if (samples.Count == 0)
        {
            return new TimelineBuckets(buckets, null, null);
        }

        // 找到时间最新的样本作为 [now] 格。
        var latestIndex = 0;
        for (var i = 1; i < samples.Count; i++)
        {
            if (samples[i].SampledAt >= samples[latestIndex].SampledAt)
            {
                latestIndex = i;
            }
        }

        var current = selector(samples[latestIndex]);
        buckets[bucketCount - 1] = current;

        var historyCount = bucketCount - 1;
        var maxAgeMinutes = historyCount * bucketWindowMinutes;
        var sums = new double[historyCount];
        var counts = new int[historyCount];
        var maxes = new double[historyCount];
        var hasValue = new bool[historyCount];

        double? peak = null;
        if (current is { } currentVal)
        {
            var latestAge = (now - samples[latestIndex].SampledAt).TotalMinutes;
            if (latestAge >= 0 && latestAge <= maxAgeMinutes)
            {
                peak = currentVal;
            }
        }

        for (var i = 0; i < samples.Count; i++)
        {
            if (i == latestIndex)
            {
                continue;
            }

            var value = selector(samples[i]);
            if (value is not { } v)
            {
                continue;
            }

            var ageMinutes = (now - samples[i].SampledAt).TotalMinutes;
            if (ageMinutes < 0 || ageMinutes > maxAgeMinutes)
            {
                continue;
            }

            if (peak is null || v > peak.Value)
            {
                peak = v;
            }

            if (historyCount == 0)
            {
                continue;
            }

            var bucketFromNow = ageMinutes >= maxAgeMinutes
                ? historyCount - 1
                : (int)Math.Floor(ageMinutes / bucketWindowMinutes);
            var bucketIndex = (historyCount - 1) - bucketFromNow;

            sums[bucketIndex] += v;
            counts[bucketIndex]++;
            if (!hasValue[bucketIndex] || v > maxes[bucketIndex])
            {
                maxes[bucketIndex] = v;
                hasValue[bucketIndex] = true;
            }
        }

        for (var i = 0; i < historyCount; i++)
        {
            if (!hasValue[i])
            {
                buckets[i] = null;
                continue;
            }

            buckets[i] = mode == TimelineAggregationMode.Average
                ? sums[i] / counts[i]
                : maxes[i];
        }

        return new TimelineBuckets(buckets, current, peak);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync();
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(10, _options.SystemSampleIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    SampleOnce();
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "宿主机指标采样失败");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
