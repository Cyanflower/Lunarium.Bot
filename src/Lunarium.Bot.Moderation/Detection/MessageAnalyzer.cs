using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Discord;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Detection;

/// <summary>脱离 Discord 实体依赖的附件输入，便于单元测试。</summary>
public readonly record struct RawAttachmentInfo(string? ContentType, string FileName);

/// <summary>脱离 Discord 实体依赖的消息分析入参。</summary>
public sealed record RawMessageInput
{
    public required ulong MessageId { get; init; }
    public required ulong GuildId { get; init; }
    public required ulong ForumChannelId { get; init; }
    public required ulong ThreadId { get; init; }
    public required ulong AuthorId { get; init; }
    public string AuthorDisplayName { get; init; } = string.Empty;
    public required DateTimeOffset CreatedAt { get; init; }
    public string Content { get; init; } = string.Empty;
    public IReadOnlyList<RawAttachmentInfo> Attachments { get; init; } = [];
    public IReadOnlyList<ulong> StickerIds { get; init; } = [];
    public IReadOnlyList<string> EmbedUrls { get; init; } = [];
    public bool HasForwardedSnapshots { get; init; }
    public ulong? ReferencedMessageId { get; init; }
    public ulong? ReferencedAuthorId { get; init; }
    public bool IsExemptAuthor { get; init; }
}

/// <summary>
/// 论坛消息归一化、实质媒体判定、可见有效字数计算与 <c>StrictKey</c> 生成器。
/// </summary>
public static class MessageAnalyzer
{
    private const int ContentSnapshotMaxLength = 500;
    private const int StrictKeyMaxLength = 256;

    private static readonly Regex CustomEmojiRegex = new(
        @"<a?:(?<name>[A-Za-z0-9_]+):[0-9]+>",
        RegexOptions.Compiled);

    private static readonly Regex PureGifUrlRegex = new(
        @"https?://(?:(?:www|media\d*|c|tenor)\.)?(?:tenor\.com|giphy\.com|klipy\.com)/\S+|https?://\S+\.gif(?:\?\S*)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex WhitespaceRegex = new(
        @"\s+",
        RegexOptions.Compiled);

    /// <summary>从 Discord <see cref="IUserMessage"/> 提取分析入参。</summary>
    public static RawMessageInput FromDiscordMessage(
        IUserMessage message,
        ulong guildId,
        ulong forumChannelId,
        ulong threadId,
        string authorDisplayName,
        bool isExemptAuthor = false)
    {
        var attachments = message.Attachments.Count == 0
            ? (IReadOnlyList<RawAttachmentInfo>)[]
            : message.Attachments
                .Select(a => new RawAttachmentInfo(a.ContentType, a.Filename ?? string.Empty))
                .ToList();

        var stickerIds = message.Stickers.Count == 0
            ? (IReadOnlyList<ulong>)[]
            : message.Stickers.Select(s => s.Id).ToList();

        var embedUrls = message.Embeds.Count == 0
            ? (IReadOnlyList<string>)[]
            : message.Embeds
                .Select(e => e.Url)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Cast<string>()
                .ToList();

        ulong? refMsgId = message.Reference?.MessageId.IsSpecified == true
            ? message.Reference.MessageId.Value
            : null;
        ulong? refAuthorId = message.ReferencedMessage?.Author?.Id;

        return new RawMessageInput
        {
            MessageId = message.Id,
            GuildId = guildId,
            ForumChannelId = forumChannelId,
            ThreadId = threadId,
            AuthorId = message.Author.Id,
            AuthorDisplayName = authorDisplayName,
            CreatedAt = message.Timestamp,
            Content = message.Content ?? string.Empty,
            Attachments = attachments,
            StickerIds = stickerIds,
            EmbedUrls = embedUrls,
            HasForwardedSnapshots = message.ForwardedMessages.Count > 0,
            ReferencedMessageId = refMsgId,
            ReferencedAuthorId = refAuthorId,
            IsExemptAuthor = isExemptAuthor,
        };
    }

    /// <summary>分析单条消息并产出 <see cref="CachedForumMessage"/>。</summary>
    public static CachedForumMessage Analyze(RawMessageInput input, int minSubstantiveChars = 5)
    {
        var hasSubstantiveAttachment = false;
        var gifAttachmentCount = 0;
        var substantiveAttachmentCount = 0;

        foreach (var attachment in input.Attachments)
        {
            if (IsGifAttachment(attachment))
            {
                gifAttachmentCount++;
            }
            else
            {
                hasSubstantiveAttachment = true;
                substantiveAttachmentCount++;
            }
        }

        var hasSubstantiveMedia = hasSubstantiveAttachment || input.HasForwardedSnapshots;
        var visibleChars = CountVisibleChars(input.Content);
        var isLowInfo = !hasSubstantiveMedia && visibleChars < minSubstantiveChars;
        var strictKey = ComputeStrictKey(input.Content, hasSubstantiveMedia, input.StickerIds, input.EmbedUrls);
        var isReplyToOther = input.ReferencedMessageId is not null
                             && input.ReferencedAuthorId is { } refAuthor
                             && refAuthor != input.AuthorId;

        var mediaSummary = BuildMediaSummary(
            substantiveAttachmentCount,
            gifAttachmentCount,
            input.StickerIds.Count,
            input.HasForwardedSnapshots);

        return new CachedForumMessage
        {
            MessageId = input.MessageId,
            GuildId = input.GuildId,
            ForumChannelId = input.ForumChannelId,
            ThreadId = input.ThreadId,
            AuthorId = input.AuthorId,
            AuthorDisplayName = input.AuthorDisplayName,
            CreatedAt = input.CreatedAt,
            Content = Truncate(input.Content, ContentSnapshotMaxLength),
            VisibleCharCount = visibleChars,
            HasSubstantiveMedia = hasSubstantiveMedia,
            MediaSummary = mediaSummary,
            IsLowInformation = isLowInfo,
            StrictKey = strictKey,
            IsReplyToOther = isReplyToOther,
            ReferencedMessageId = input.ReferencedMessageId,
            ReferencedAuthorId = input.ReferencedAuthorId,
            IsExemptAuthor = input.IsExemptAuthor,
        };
    }

    /// <summary>计算多条 2 分钟连发消息拼接后的有效字数。</summary>
    public static int CountMergedVisibleChars(IEnumerable<string> contents)
    {
        var total = 0;
        foreach (var text in contents)
        {
            total += CountVisibleChars(text);
        }

        return total;
    }

    /// <summary>
    /// 去掉 Discord 自定义表情、纯 GIF 链接、Unicode Emoji、标点与空白后，统计剩余有效字数（按 Rune 计）。
    /// </summary>
    public static int CountVisibleChars(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return 0;
        }

        var stripped = CustomEmojiRegex.Replace(content, string.Empty);
        stripped = PureGifUrlRegex.Replace(stripped, string.Empty);

        var count = 0;
        foreach (var rune in stripped.EnumerateRunes())
        {
            if (IsIgnoredRune(rune))
            {
                continue;
            }

            count++;
        }

        return count;
    }

    /// <summary>
    /// 计算精确重复键（<c>strict_key</c>）：
    /// NFKC 归一化 → 小写 → 自定义表情转 <c>:name:</c> → 折叠空白；
    /// 含实质附件/转发返回 <c>null</c>；纯贴纸回退为 <c>sticker:...</c>；纯 GIF 回退为归一化 GIF URL。
    /// </summary>
    public static string? ComputeStrictKey(
        string? content,
        bool hasSubstantiveMedia,
        IReadOnlyList<ulong> stickerIds,
        IReadOnlyList<string> embedUrls)
    {
        if (hasSubstantiveMedia)
        {
            return null;
        }

        var text = content ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(text))
        {
            var normalized = text.Normalize(NormalizationForm.FormKC);
            normalized = CustomEmojiRegex.Replace(normalized, match => $" :{match.Groups["name"].Value}: ");
            normalized = WhitespaceRegex.Replace(normalized, " ").Trim().ToLowerInvariant();
            if (normalized.Length > 0)
            {
                return normalized.Length <= StrictKeyMaxLength
                    ? normalized
                    : normalized[..StrictKeyMaxLength];
            }
        }

        if (stickerIds.Count > 0)
        {
            var sorted = stickerIds.OrderBy(id => id);
            return $"sticker:{string.Join(',', sorted)}";
        }

        foreach (var url in embedUrls)
        {
            if (PureGifUrlRegex.IsMatch(url))
            {
                var normalizedUrl = url.Trim().ToLowerInvariant();
                return normalizedUrl.Length <= StrictKeyMaxLength
                    ? normalizedUrl
                    : normalizedUrl[..StrictKeyMaxLength];
            }
        }

        return null;
    }

    private static bool IsGifAttachment(RawAttachmentInfo attachment)
    {
        if (!string.IsNullOrWhiteSpace(attachment.ContentType)
            && attachment.ContentType.StartsWith("image/gif", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return attachment.FileName.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnoredRune(Rune rune)
    {
        var value = rune.Value;

        if (Rune.IsWhiteSpace(rune))
        {
            return true;
        }

        // Emoji 连接符、变体选择符、肤色修饰符、旗帜区域码、Tag 字符
        if (value is 0x200D or 0xFE0E or 0xFE0F or 0x20E3
            || (value is >= 0x1F3FB and <= 0x1F3FF)
            || (value is >= 0x1F1E6 and <= 0x1F1FF)
            || (value is >= 0xE0020 and <= 0xE007F))
        {
            return true;
        }

        // Unicode Emoji 主要区段
        if ((value is >= 0x1F000 and <= 0x1FAFF)
            || (value is >= 0x2600 and <= 0x27BF)
            || (value is >= 0x2300 and <= 0x23FF)
            || (value is >= 0x2B00 and <= 0x2BFF)
            || (value is >= 0x2194 and <= 0x21AA)
            || value is 0x203C or 0x2049 or 0x2122 or 0x2139 or 0x2934 or 0x2935 or 0x3030 or 0x303D or 0x3297 or 0x3299)
        {
            return true;
        }

        var category = Rune.GetUnicodeCategory(rune);
        return category is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation
            or UnicodeCategory.MathSymbol
            or UnicodeCategory.CurrencySymbol
            or UnicodeCategory.ModifierSymbol
            or UnicodeCategory.OtherSymbol
            or UnicodeCategory.Format
            or UnicodeCategory.Control
            or UnicodeCategory.SpaceSeparator
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;
    }

    private static string? BuildMediaSummary(
        int substantiveAttachments,
        int gifAttachments,
        int stickers,
        bool hasForwarded)
    {
        var parts = new List<string>(4);
        if (substantiveAttachments > 0)
        {
            parts.Add($"实质附件x{substantiveAttachments}");
        }

        if (gifAttachments > 0)
        {
            parts.Add($"GIFx{gifAttachments}");
        }

        if (stickers > 0)
        {
            parts.Add($"贴纸x{stickers}");
        }

        if (hasForwarded)
        {
            parts.Add("转发消息");
        }

        return parts.Count == 0 ? null : string.Join(" / ", parts);
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text;
        }

        return text[..maxLength];
    }
}
