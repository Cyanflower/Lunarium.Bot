using System.Globalization;
using System.Text.RegularExpressions;

namespace Lunarium.Bot.Framework;

/// <summary>
/// 解析可选的相对时长参数：<c>m</c> / <c>h</c> / <c>d</c> / <c>w</c>，支持 <c>1d12h</c> 这样的组合。
/// <para>空值或纯空白表示永久，解析成功时 <c>duration</c> 为 <c>null</c>。</para>
/// </summary>
public static class DurationParser
{
    private static readonly Regex SegmentRegex = new(
        @"(?<value>\d+)(?<unit>[mhdw])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>最短可解析时长：1 分钟。</summary>
    public const long MinDurationSeconds = 60;

    /// <summary>最长可解析时长：3650 天（约 10 年）。</summary>
    public const long MaxDurationSeconds = 3650L * 24 * 60 * 60;

    /// <summary>
    /// 解析时长字符串；空值表示永久（<paramref name="duration"/> 返回 <c>null</c>）。
    /// </summary>
    public static bool TryParse(string? raw, out TimeSpan? duration, out string error)
    {
        duration = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var value = raw.Trim();
        var matches = SegmentRegex.Matches(value);

        if (matches.Count == 0)
        {
            error = "时长格式无效，示例：30m、12h、7d、1d12h";
            return false;
        }

        // 必须整段都由「正整数 + 单位」组成，拒绝空格、负号、小数点等非法字符
        var consumed = string.Concat(matches.Select(match => match.Value));
        if (!string.Equals(consumed, value, StringComparison.OrdinalIgnoreCase))
        {
            error = "时长格式无效，示例：30m、12h、7d、1d12h";
            return false;
        }

        long totalSeconds = 0;

        foreach (Match match in matches)
        {
            if (!int.TryParse(match.Groups["value"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
                || amount <= 0)
            {
                error = "时长的每一段都必须是正整数";
                return false;
            }

            var unitSeconds = match.Groups["unit"].Value.ToLowerInvariant() switch
            {
                "m" => 60L,
                "h" => 3600L,
                "d" => 86400L,
                "w" => 604800L,
                _ => 0L
            };

            if (unitSeconds == 0 || amount > (MaxDurationSeconds - totalSeconds) / unitSeconds)
            {
                error = "时长必须在 1 分钟到 3650 天之间";
                return false;
            }

            totalSeconds += amount * unitSeconds;
        }

        if (totalSeconds < MinDurationSeconds)
        {
            error = "时长必须在 1 分钟到 3650 天之间";
            return false;
        }

        duration = TimeSpan.FromSeconds(totalSeconds);
        return true;
    }
}
