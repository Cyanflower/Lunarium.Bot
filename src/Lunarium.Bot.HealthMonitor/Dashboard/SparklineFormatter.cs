using System.Globalization;
using Lunarium.Bot.HealthMonitor.HostMetrics;

namespace Lunarium.Bot.HealthMonitor.Dashboard;

/// <summary>
/// 8 级 Braille Sparkline、磁盘进度条与宿主机容量/时长格式化纯函数工具。
/// </summary>
public static class SparklineFormatter
{
    private const string Blocks = "⡀⣀⣄⣤⣦⣶⣷⣿";
    private const string PartialBlocks = "▏▎▍▌▋▊▉";
    private const char EmptyGlyph = '·';

    /// <summary>将时间轴桶映射为等长 Sparkline 字符串（<see langword="null"/> 映射为 <c>·</c>）。</summary>
    public static string FormatBuckets(TimelineBuckets timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);

        var chars = new char[timeline.Buckets.Length];
        for (var i = 0; i < timeline.Buckets.Length; i++)
        {
            var value = timeline.Buckets[i];
            if (value is not { } pct || double.IsNaN(pct))
            {
                chars[i] = EmptyGlyph;
                continue;
            }

            var clamped = Math.Clamp(pct, 0.0, 100.0);
            var level = (int)Math.Round(clamped / 100.0 * (Blocks.Length - 1), MidpointRounding.AwayFromZero);
            level = Math.Clamp(level, 0, Blocks.Length - 1);
            chars[i] = Blocks[level];
        }

        return new string(chars);
    }

    /// <summary>将百分比渲染为等宽分数方块进度条（固定长度 <paramref name="width"/>）。</summary>
    public static string FormatProgressBar(double? percent, int width = 10)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);

        if (percent is not { } pct || !double.IsFinite(pct))
        {
            return new string(' ', width);
        }

        var clamped = Math.Clamp(pct, 0.0, 100.0);
        var filledEighths = (int)Math.Round(clamped / 100.0 * (width * 8), MidpointRounding.AwayFromZero);
        var fullBlocks = filledEighths / 8;
        var remainder = filledEighths % 8;

        if (fullBlocks >= width)
        {
            return new string('█', width);
        }

        var chars = new char[width];
        Array.Fill(chars, ' ');
        for (var i = 0; i < fullBlocks; i++)
        {
            chars[i] = '█';
        }

        if (remainder > 0)
        {
            chars[fullBlocks] = PartialBlocks[remainder - 1];
        }

        return new string(chars);
    }

    public static string FormatPercent(double? value) =>
        value is { } pct && double.IsFinite(pct)
            ? $"{Math.Clamp(pct, 0.0, 100.0),3:F0}%"
            : "N/A ";

    public static string FormatCompactPercent(double? value) =>
        value is { } pct && double.IsFinite(pct)
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(pct, 0.0, 100.0):F0}%")
            : "N/A";

    public static string FormatMbPair(int usedMb, int totalMb)
    {
        if (totalMb <= 0)
        {
            return "N/A";
        }

        if (totalMb >= 4096)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{usedMb / 1024.0:F1} / {totalMb / 1024.0:F1} GB");
        }

        return $"{usedMb} / {totalMb} MB";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "N/A";
        }

        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;

        if (bytes >= gb)
        {
            return $"{bytes / gb:F2} GB";
        }

        if (bytes >= mb)
        {
            return $"{bytes / mb:F1} MB";
        }

        if (bytes >= kb)
        {
            return $"{bytes / kb:F0} KB";
        }

        return $"{bytes} B";
    }

    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is not { } span || span < TimeSpan.Zero)
        {
            return "N/A";
        }

        if (span.TotalDays >= 1)
        {
            return $"{(int)span.TotalDays}d {span.Hours}h {span.Minutes}m";
        }

        if (span.TotalHours >= 1)
        {
            return $"{span.Hours}h {span.Minutes}m";
        }

        if (span.TotalMinutes >= 1)
        {
            return $"{span.Minutes}m {span.Seconds}s";
        }

        return $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))}s";
    }

    /// <summary>生成磁盘进度条文本行（仅进度条本体使用单反引号保留空格宽度）。</summary>
    public static string FormatDiskProgressLine(HostMetricsSnapshot snapshot, int barWidth = 10)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var bar = FormatProgressBar(snapshot.DiskTimeline.Current, barWidth);
        var pct = FormatCompactPercent(snapshot.DiskTimeline.Current);
        if (snapshot.LatestSample?.Disk is { TotalMb: > 0 } disk)
        {
            return $"DISK `{bar}` {pct} ({FormatMbPair(disk.UsedMb, disk.TotalMb)})";
        }

        return $"DISK `{bar}` {pct}";
    }

    /// <summary>生成 CPU 字段纯文本内容（无反引号）。</summary>
    public static string FormatCpuFieldValue(HostMetricsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var bar = FormatBuckets(snapshot.CpuTimeline);
        var pct = FormatCompactPercent(snapshot.CpuTimeline.Current);
        var peak = snapshot.CpuTimeline.Peak1h is { } p
            ? string.Create(CultureInfo.InvariantCulture, $"1h 峰 {p:F0}%")
            : "采集中";
        return $"{bar} {pct}\n{peak}";
    }

    /// <summary>生成 MEM 字段纯文本内容（无反引号）。</summary>
    public static string FormatMemoryFieldValue(HostMetricsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var bar = FormatBuckets(snapshot.MemoryTimeline);
        var pct = FormatCompactPercent(snapshot.MemoryTimeline.Current);
        var detail = snapshot.LatestSample?.Memory is { MemTotalMb: > 0 } mem
            ? FormatMbPair(mem.MemUsedMb, mem.MemTotalMb)
            : "N/A";
        return $"{bar} {pct}\n{detail}";
    }

    /// <summary>生成 SWAP 字段纯文本内容（无反引号）。</summary>
    public static string FormatSwapFieldValue(HostMetricsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.LatestSample?.Memory is { SwapTotalMb: > 0 } swap)
        {
            return $"{FormatBuckets(snapshot.SwapTimeline)} {FormatCompactPercent(snapshot.SwapTimeline.Current)}\n{FormatMbPair(swap.SwapUsedMb, swap.SwapTotalMb)}";
        }

        if (snapshot.StaticInfo.SwapTotalMb > 0)
        {
            return $"{FormatBuckets(snapshot.SwapTimeline)} {FormatCompactPercent(snapshot.SwapTimeline.Current)}\n{FormatMbPair(0, snapshot.StaticInfo.SwapTotalMb)}";
        }

        return "····· N/A\n未启用";
    }
}
