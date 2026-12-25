namespace Lunarium.Bot.HealthMonitor.HostMetrics;

/// <summary>宿主机静态硬件与运行时信息。</summary>
public sealed record SystemInfo
{
    public string OsVersion { get; init; } = "Unknown";
    public string KernelVersion { get; init; } = "Unknown";
    public string DotNetVersion { get; init; } = "Unknown";
    public string HostName { get; init; } = "Unknown";
    public string Cpu { get; init; } = "Unknown";
    public int CpuCount { get; init; }
    public int MemTotalMb { get; init; }
    public int SwapTotalMb { get; init; }
    public int DiskTotalMb { get; init; }
    public string DiskMountPath { get; init; } = "/";
}

/// <summary>Linux 1/5/15 分钟系统平均负载（浮点）。</summary>
public readonly record struct LoadAvg(double Avg1m, double Avg5m, double Avg15m);

/// <summary>单次读取 <c>/proc/stat</c> 首行获得的累计 CPU Tick。</summary>
public readonly record struct CpuTicksSnapshot(ulong Total, ulong Idle);

/// <summary>单次读取 <c>/proc/meminfo</c> 获得的内存与 Swap 快照（单位：MB）。</summary>
public readonly record struct MemorySnapshot(
    int MemTotalMb,
    int MemAvailableMb,
    int MemUsedMb,
    int MemFreeMb,
    int CachedMb,
    int SwapTotalMb,
    int SwapUsedMb);

/// <summary>目标挂载点磁盘快照（单位：MB）。</summary>
public readonly record struct DiskSnapshot(
    string MountPath,
    int TotalMb,
    int UsedMb,
    int AvailableMb);

/// <summary>单次宿主机指标采样。</summary>
public sealed record SystemSample(
    DateTimeOffset SampledAt,
    double? CpuUsagePercent,
    LoadAvg? LoadAvg,
    MemorySnapshot? Memory,
    DiskSnapshot? Disk)
{
    public double? MemoryUsagePercent => Memory is { MemTotalMb: > 0 } m
        ? Math.Clamp(m.MemUsedMb * 100.0 / m.MemTotalMb, 0.0, 100.0)
        : null;

    public double? SwapUsagePercent => Memory is { SwapTotalMb: > 0 } m
        ? Math.Clamp(m.SwapUsedMb * 100.0 / m.SwapTotalMb, 0.0, 100.0)
        : null;

    public double? DiskUsagePercent => Disk is { TotalMb: > 0 } d
        ? Math.Clamp(d.UsedMb * 100.0 / d.TotalMb, 0.0, 100.0)
        : null;
}

/// <summary>时间轴桶聚合模式。</summary>
public enum TimelineAggregationMode
{
    Average,
    Max
}

/// <summary>5 格时间轴桶结果（<see cref="Buckets"/> 顺序为 <c>[60m][45m][30m][15m][now]</c>，无数据桶为 <see langword="null"/>）。</summary>
public sealed record TimelineBuckets(
    double?[] Buckets,
    double? Current,
    double? Peak1h);

/// <summary>供展示板渲染的宿主机指标聚合快照。</summary>
public sealed record HostMetricsSnapshot(
    SystemInfo StaticInfo,
    DateTimeOffset? LastSampledAt,
    TimeSpan? SystemUptime,
    SystemSample? LatestSample,
    int SampleCount,
    TimelineBuckets CpuTimeline,
    TimelineBuckets MemoryTimeline,
    TimelineBuckets SwapTimeline,
    TimelineBuckets DiskTimeline);
