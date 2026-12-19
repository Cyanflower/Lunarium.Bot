using System.Text;
using System.Text.RegularExpressions;

namespace Lunarium.Bot.Moderation.Triage;

/// <summary>
/// AI 预审文案的展示层安全清理：保留简单 Discord Markdown 换行，过滤提及/链接/代码块等高风险格式。
/// </summary>
internal static class TriageTextSanitizer
{
    public const int SummaryMaxLength = 240;
    public const int SummaryMaxLines = 5;
    public const int AntiEvasionNoteMaxLength = 120;

    private static readonly Regex CustomEmojiRegex = new(
        @"<a?:([A-Za-z0-9_]+):\d+>",
        RegexOptions.Compiled);

    private static readonly Regex MentionRegex = new(
        @"<(?:@[!&]?|#)\d+>",
        RegexOptions.Compiled);

    private static readonly Regex EveryoneRegex = new(
        @"@(everyone|here)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MarkdownLinkRegex = new(
        @"\[([^\]]+)\]\([^)]+\)",
        RegexOptions.Compiled);

    private static readonly Regex UrlRegex = new(
        @"https?://\S+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadingPrefixRegex = new(
        @"^\s{0,3}#{1,6}\s*",
        RegexOptions.Compiled);

    private static readonly Regex ListBulletPrefixRegex = new(
        @"^\s*[-*+]\s+",
        RegexOptions.Compiled);

    private static readonly Regex PlainFormattingRegex = new(
        @"[*_~`]+",
        RegexOptions.Compiled);

    private static readonly Regex WhitespaceRegex = new(
        @"\s+",
        RegexOptions.Compiled);

    private static readonly Regex CodeFenceLineRegex = new(
        @"(?m)^[ \t]*```[^\r\n]*$",
        RegexOptions.Compiled);

    /// <summary>归一化 AI Summary：保留简单 Markdown 换行，清洗危险提及/链接并限制行数和长度。</summary>
    public static string NormalizeSummary(string? raw, int maxLength = SummaryMaxLength)
    {
        var core = SanitizeCore(raw);
        if (core.Length == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        var previousBlank = true;
        foreach (var rawLine in core.Split('\n'))
        {
            var line = HeadingPrefixRegex.Replace(rawLine.TrimEnd(), string.Empty).TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                if (!previousBlank && lines.Count > 0)
                {
                    lines.Add(string.Empty);
                }

                previousBlank = true;
                continue;
            }

            lines.Add(line);
            previousBlank = false;
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var truncated = false;
        if (lines.Count > SummaryMaxLines)
        {
            lines = lines.Take(SummaryMaxLines).ToList();
            truncated = true;
        }

        var joined = string.Join('\n', lines).Trim();
        if (joined.Length > maxLength)
        {
            joined = TruncatePreservingLines(joined, maxLength);
            truncated = true;
        }
        else if (truncated)
        {
            joined += "…";
        }

        return joined;
    }

    /// <summary>转成单行纯文本，供操作日志、生效原因、账本摘要等非卡片场景使用。</summary>
    public static string ToPlainText(string? raw, int maxLength = 200)
    {
        var core = SanitizeCore(raw);
        if (core.Length == 0)
        {
            return string.Empty;
        }

        var lines = core.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .Select(line => ListBulletPrefixRegex.Replace(line, string.Empty))
            .ToList();
        var text = string.Join(" ", lines);
        text = PlainFormattingRegex.Replace(text, string.Empty);
        text = WhitespaceRegex.Replace(text, " ").Trim();
        return text.Length <= maxLength ? text : TruncateText(text, maxLength);
    }

    private static string SanitizeCore(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        text = CustomEmojiRegex.Replace(text, m => $":{m.Groups[1].Value}:");
        text = MentionRegex.Replace(text, string.Empty);
        text = EveryoneRegex.Replace(text, string.Empty);
        text = MarkdownLinkRegex.Replace(text, "$1");
        text = UrlRegex.Replace(text, string.Empty);
        text = CodeFenceLineRegex.Replace(text, string.Empty);
        text = text.Replace("```", string.Empty, StringComparison.Ordinal);

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\n' || ch == '\t')
            {
                builder.Append(ch);
            }
            else if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString().Trim();
    }

    private static string TruncatePreservingLines(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var contentLimit = Math.Max(0, maxLength - 1);
        var newlineIndex = contentLimit > 0 ? text.LastIndexOf('\n', contentLimit - 1) : -1;
        var cut = newlineIndex > 0 && newlineIndex >= Math.Min(contentLimit / 2, 40)
            ? newlineIndex
            : contentLimit;
        var prefix = SafePrefix(text, cut).TrimEnd();
        return prefix + "…";
    }

    private static string TruncateText(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var contentLimit = Math.Max(0, maxLength - 1);
        return SafePrefix(text, contentLimit).TrimEnd() + "…";
    }

    private static string SafePrefix(string text, int length)
    {
        var safeLength = Math.Clamp(length, 0, text.Length);
        if (safeLength > 0 && char.IsHighSurrogate(text[safeLength - 1]))
        {
            safeLength--;
        }

        return text[..safeLength];
    }
}
