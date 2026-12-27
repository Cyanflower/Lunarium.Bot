using Discord;

namespace Lunarium.Bot.DataCenter.Utils;

/// <summary>
/// 格式化写入 <c>message_main.content</c> 的消息文本与媒体占位符。
/// </summary>
internal static class MessageContentFormatter
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".avif", ".heic", ".heif", ".svg",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".webm", ".mkv", ".avi", ".wmv", ".flv", ".m4v",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".ogg", ".flac", ".m4a", ".opus", ".aac", ".wma",
    };

    /// <summary>
    /// 从 Discord 消息对象生成入库文本。
    /// 首楼正文已在 <c>posts_main.first_message_content</c> 保存，因此 <paramref name="isCreateThread"/> 为 <c>true</c> 时固定返回 <c>null</c>。
    /// </summary>
    public static string? Format(IMessage message, bool isCreateThread)
    {
        if (isCreateThread)
        {
            return null;
        }

        List<(string? ContentType, string? Filename)>? attachments = null;
        if (message.Attachments is { Count: > 0 } rawAttachments)
        {
            attachments = new List<(string? ContentType, string? Filename)>(rawAttachments.Count);
            foreach (var attachment in rawAttachments)
            {
                attachments.Add((attachment.ContentType, attachment.Filename));
            }
        }

        return Format(
            message.Content,
            attachments,
            message.Stickers?.Count ?? 0,
            message.Embeds?.Count ?? 0,
            isCreateThread: false);
    }

    internal static string? Format(
        string? content,
        IReadOnlyList<(string? ContentType, string? Filename)>? attachments,
        int stickerCount,
        int embedCount,
        bool isCreateThread)
    {
        if (isCreateThread)
        {
            return null;
        }

        var sanitized = PgText.Sanitize(content);
        var hasText = !string.IsNullOrWhiteSpace(sanitized);

        var imageCount = 0;
        var videoCount = 0;
        var audioCount = 0;
        var fileCount = 0;

        if (attachments is { Count: > 0 })
        {
            foreach (var (contentType, filename) in attachments)
            {
                switch (ClassifyAttachment(contentType, filename))
                {
                    case AttachmentKind.Image:
                        imageCount++;
                        break;
                    case AttachmentKind.Video:
                        videoCount++;
                        break;
                    case AttachmentKind.Audio:
                        audioCount++;
                        break;
                    default:
                        fileCount++;
                        break;
                }
            }
        }

        var tags = new List<string>(5);
        AppendTag(tags, "图片", imageCount);
        AppendTag(tags, "视频", videoCount);
        AppendTag(tags, "音频", audioCount);
        AppendTag(tags, "文件", fileCount);
        AppendTag(tags, "贴纸", stickerCount);

        // 仅在无正文且无附件/贴纸时为 Embed 生成 [卡片]，避免普通含链接文本被自动预览误标。
        if (!hasText && tags.Count == 0 && embedCount > 0)
        {
            AppendTag(tags, "卡片", embedCount);
        }

        if (hasText && tags.Count > 0)
        {
            return $"{sanitized}\n{string.Join(' ', tags)}";
        }

        if (hasText)
        {
            return sanitized!;
        }

        if (tags.Count > 0)
        {
            return string.Join(' ', tags);
        }

        return string.Empty;
    }

    private static AttachmentKind ClassifyAttachment(string? contentType, string? filename)
    {
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            var trimmed = contentType.Trim();
            if (trimmed.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return AttachmentKind.Image;
            }

            if (trimmed.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            {
                return AttachmentKind.Video;
            }

            if (trimmed.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                return AttachmentKind.Audio;
            }

            return AttachmentKind.File;
        }

        if (!string.IsNullOrWhiteSpace(filename))
        {
            var ext = Path.GetExtension(filename.Trim());
            if (ImageExtensions.Contains(ext))
            {
                return AttachmentKind.Image;
            }

            if (VideoExtensions.Contains(ext))
            {
                return AttachmentKind.Video;
            }

            if (AudioExtensions.Contains(ext))
            {
                return AttachmentKind.Audio;
            }
        }

        return AttachmentKind.File;
    }

    private static void AppendTag(List<string> tags, string label, int count)
    {
        if (count <= 0)
        {
            return;
        }

        tags.Add(count == 1 ? $"[{label}]" : $"[{label}×{count}]");
    }

    private enum AttachmentKind
    {
        Image,
        Video,
        Audio,
        File,
    }
}
