using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Models.Database;
using Lunarium.Bot.DataCenter.Utils;

namespace Lunarium.Bot.DataCenter.Tests;

public sealed class MessageContentFormatterTests
{
    [Fact]
    public void Format_CreateThread_AlwaysReturnsNull()
    {
        var result = MessageContentFormatter.Format(
            content: "首楼正文",
            attachments: [("image/png", "cover.png")],
            stickerCount: 1,
            embedCount: 2,
            isCreateThread: true);

        Assert.Null(result);
    }

    [Fact]
    public void Format_PlainText_SanitizesNul()
    {
        var result = MessageContentFormatter.Format(
            content: "你好\0世界",
            attachments: null,
            stickerCount: 0,
            embedCount: 0,
            isCreateThread: false);

        Assert.Equal("你好世界", result);
    }

    [Fact]
    public void Format_TextWithSingleAndMultipleSameTypeAttachments()
    {
        var single = MessageContentFormatter.Format(
            content: "正文",
            attachments: [("image/png", "a.png")],
            stickerCount: 0,
            embedCount: 0,
            isCreateThread: false);
        var multiple = MessageContentFormatter.Format(
            content: "正文",
            attachments: [("image/png", "a.png"), ("image/jpeg", "b.jpg")],
            stickerCount: 0,
            embedCount: 0,
            isCreateThread: false);

        Assert.Equal("正文\n[图片]", single);
        Assert.Equal("正文\n[图片×2]", multiple);
    }

    [Fact]
    public void Format_MixedMimeAndExtensionFallback_UsesFixedOrderAndCounts()
    {
        var result = MessageContentFormatter.Format(
            content: null,
            attachments:
            [
                ("application/pdf", "doc.pdf"),
                (null, "photo.WEBP"),
                ("image/gif", "anim.gif"),
                (null, "clip.mp4"),
                ("audio/ogg", "voice.ogg"),
                (null, "archive.zip"),
            ],
            stickerCount: 1,
            embedCount: 3,
            isCreateThread: false);

        Assert.Equal("[图片×2] [视频] [音频] [文件×2] [贴纸]", result);
    }

    [Fact]
    public void Format_EmbedOnly_ReturnsCardTag_WhileTextWithLinkPreviewDoesNot()
    {
        var singleCard = MessageContentFormatter.Format(
            content: "   ",
            attachments: null,
            stickerCount: 0,
            embedCount: 1,
            isCreateThread: false);
        var multiCard = MessageContentFormatter.Format(
            content: null,
            attachments: null,
            stickerCount: 0,
            embedCount: 2,
            isCreateThread: false);
        var textWithPreview = MessageContentFormatter.Format(
            content: "看这个 https://example.com",
            attachments: null,
            stickerCount: 0,
            embedCount: 1,
            isCreateThread: false);

        Assert.Equal("[卡片]", singleCard);
        Assert.Equal("[卡片×2]", multiCard);
        Assert.Equal("看这个 https://example.com", textWithPreview);
    }

    [Fact]
    public void Format_EmptyMessage_ReturnsEmptyString()
    {
        var result = MessageContentFormatter.Format(
            content: null,
            attachments: null,
            stickerCount: 0,
            embedCount: 0,
            isCreateThread: false);

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void MessageDataDb_RoundTripsContent_AndSanitizesNul()
    {
        var domain = new MessageData
        {
            MessageId = 1001,
            AuthorId = 2002,
            CreatedAt = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero),
            GuildId = 3003,
            ChannelId = 4004,
            ThreadId = 5005,
            MessageJumpUrl = "https://discord.com/channels/3003/5005/1001",
            Content = "a\0b\n[图片]",
            IsCreateThread = false,
            IsUpdate = false,
        };

        var db = MessageDataDb.FromDomain(domain);
        var back = db.ToDomain();

        Assert.Equal("ab\n[图片]", db.Content);
        Assert.Equal("ab\n[图片]", back.Content);

        var nullDomain = new MessageData
        {
            MessageId = 1002,
            AuthorId = 2002,
            CreatedAt = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero),
            GuildId = 3003,
            ChannelId = 4004,
            ThreadId = 5005,
            MessageJumpUrl = "https://discord.com/channels/3003/5005/1002",
            Content = null,
            IsCreateThread = true,
            IsUpdate = false,
        };

        Assert.Null(MessageDataDb.FromDomain(nullDomain).ToDomain().Content);
    }
}
