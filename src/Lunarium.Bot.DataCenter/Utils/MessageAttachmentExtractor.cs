using Discord;

namespace Lunarium.Bot.DataCenter.Utils;

/// <summary>
/// 统一提取 Discord 消息中的图片附件与外链图片 Embed URL。
/// </summary>
internal static class MessageAttachmentExtractor
{
    private static readonly string[] ImageExtensions =
    [
        ".jpg", ".jpeg", ".png", ".gif", ".gifv", ".webp", ".bmp", ".avif"
    ];

    /// <summary>
    /// 判断附件是否为图片（按扩展名或 MIME <c>image/*</c> 判定）。
    /// </summary>
    public static bool IsImageAttachment(IAttachment attachment)
    {
        if (attachment is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(attachment.Filename))
        {
            foreach (var ext in ImageExtensions)
            {
                if (attachment.Filename.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>
    /// 提取消息中的图片附件与图片/Gifv Embed URL（按出现顺序去重；Embed 优先使用 Discord <c>ProxyUrl</c>）。
    /// </summary>
    public static List<string> ExtractImageUrls(IMessage? message)
    {
        if (message is null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (message.Attachments is not null)
        {
            foreach (var attachment in message.Attachments)
            {
                if (!IsImageAttachment(attachment) || string.IsNullOrWhiteSpace(attachment.Url))
                {
                    continue;
                }

                var trimmed = attachment.Url.Trim();
                if (seen.Add(trimmed))
                {
                    result.Add(trimmed);
                }
            }
        }

        if (message.Embeds is not null)
        {
            foreach (var embed in message.Embeds)
            {
                if (!embed.Thumbnail.HasValue || (embed.Type != EmbedType.Image && embed.Type != EmbedType.Gifv))
                {
                    continue;
                }

                var thumb = embed.Thumbnail.Value;
                var candidate = !string.IsNullOrWhiteSpace(thumb.ProxyUrl) ? thumb.ProxyUrl : thumb.Url;
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                var trimmed = candidate.Trim();
                if (seen.Add(trimmed))
                {
                    result.Add(trimmed);
                }
            }
        }

        return result;
    }
}
