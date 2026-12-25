using System.Globalization;

namespace Lunarium.Bot.PgSqlMonitor.Monitoring;

/// <summary>与 <c>HealthMonitor</c> 宿主机面板一致的 Braille 趋势条、分数进度条与格式化纯函数。</summary>
public static class PgSparklineFormatter
{
    private const string Blocks = "⡀⣀⣄⣤⣦⣶⣷⣿";
    private const string PartialBlocks = "▏▎▍▌▋▊▉";
    private const char EmptyGlyph = '·';

    /// <summary>按固定上限把数值桶映射为 8 级 Braille 趋势字符串（无样本为 <c>·</c>）。</summary>
    public static string FormatBuckets(double?[] buckets, double? scaleMax = null)
    {
        ArgumentNullException.ThrowIfNull(buckets);

        var max = scaleMax ?? buckets.Where(v => v is { } x && double.IsFinite(x) && x > 0).Select(v => v!.Value).DefaultIfEmpty(0).Max();
        var chars = new char[buckets.Length];

        for (var i = 0; i < buckets.Length; i++)
        {
            if (buckets[i] is not { } value || !double.IsFinite(value))
            {
                chars[i] = EmptyGlyph;
                continue;
            }

            var pct = max <= 0 ? 0.0 : Math.Clamp(value / max * 100.0, 0.0, 100.0);
            var level = (int)Math.Round(pct / 100.0 * (Blocks.Length - 1), MidpointRounding.AwayFromZero);
            chars[i] = Blocks[Math.Clamp(level, 0, Blocks.Length - 1)];
        }

        return new string(chars);
    }

    /// <summary>渲染等宽分数方块进度条（固定长度 <paramref name="width"/>）。</summary>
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
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / gb:F2} GB");
        }

        if (bytes >= mb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / mb:F1} MB");
        }

        if (bytes >= kb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / kb:F0} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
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

    public static string FormatCompactCount(long count)
    {
        if (count >= 1_000_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{count / 1_000_000_000.0:F2}B");
        }

        if (count >= 1_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{count / 1_000_000.0:F1}M");
        }

        if (count >= 1_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{count / 1_000.0:F1}K");
        }

        return count.ToString(CultureInfo.InvariantCulture);
    }
}
