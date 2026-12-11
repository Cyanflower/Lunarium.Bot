using System.Globalization;
using System.Text.RegularExpressions;

namespace Lunarium.Bot.Archive.AppInteractionService;

/// <summary><c>/优先归档</c> 的帖子目标与时长解析。</summary>
internal static class PriorityArchiveInputParser
{
    private static readonly Regex MentionRegex = new(
        @"^<#(?<id>\d+)>$",
        RegexOptions.Compiled);

    private static readonly Regex UrlRegex = new(
        @"^https?://(?:(?:ptb|canary)\.)?(?:discord\.com|discordapp\.com)/channels/(?<guild>\d+)/(?<thread>\d+)(?:/\d+)?/?(?:\?[^#]*)?(?:#.*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DurationSegmentRegex = new(
        @"(?<value>\d+)(?<unit>[mhdw])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const long MinDurationSeconds = 60;
    private const long MaxDurationSeconds = 3650L * 24 * 60 * 60;

    /// <summary>
    /// 解析帖子目标：纯数字 snowflake、频道提及 <c>&lt;#123&gt;</c> 或 Discord 链接。
    /// </summary>
    public static bool TryParseThreadTarget(
        string raw,
        out ulong threadId,
        out ulong? urlGuildId,
        out string error)
    {
        threadId = 0;
        urlGuildId = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "帖子标识不能为空";
            return false;
        }

        var value = raw.Trim();

        var mentionMatch = MentionRegex.Match(value);
        if (mentionMatch.Success)
        {
            return TryReadSnowflake(mentionMatch.Groups["id"].Value, out threadId, out error);
        }

        var urlMatch = UrlRegex.Match(value);
        if (urlMatch.Success)
        {
            if (!ulong.TryParse(urlMatch.Groups["guild"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var guildId)
                || guildId == 0)
            {
                error = "Discord 链接中的服务器 ID 无效";
                return false;
            }

            if (!TryReadSnowflake(urlMatch.Groups["thread"].Value, out threadId, out error))
            {
                return false;
            }

            urlGuildId = guildId;
            return true;
        }

        if (ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            if (parsed == 0)
            {
                error = "帖子 ID 必须大于 0";
                return false;
            }

            threadId = parsed;
            return true;
        }

        error = "无法识别的帖子标识，请提供帖子 ID、频道提及或 Discord 链接";
        return false;
    }

    /// <summary>
    /// 解析时长：<c>m</c> / <c>h</c> / <c>d</c> / <c>w</c>，支持 <c>1d12h</c> 这样的组合；
    /// 空值表示永久（<c>duration = null</c>）。
    /// </summary>
    public static bool TryParseDuration(string? raw, out TimeSpan? duration, out string error)
    {
        duration = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var value = raw.Trim();
        var matches = DurationSegmentRegex.Matches(value);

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

    private static bool TryReadSnowflake(string raw, out ulong threadId, out string error)
    {
        error = string.Empty;

        if (!ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out threadId))
        {
            error = "帖子 ID 必须是有效的 snowflake";
            return false;
        }

        if (threadId == 0)
        {
            error = "帖子 ID 必须大于 0";
            return false;
        }

        return true;
    }
}
