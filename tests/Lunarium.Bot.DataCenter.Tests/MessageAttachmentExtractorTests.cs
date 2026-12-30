using System.Collections.Immutable;
using System.Reflection;
using Discord;
using Lunarium.Bot.DataCenter.Utils;

namespace Lunarium.Bot.DataCenter.Tests;

public sealed class MessageAttachmentExtractorTests
{
    [Fact]
    public void IsImageAttachment_MatchesExtensionsAndContentType_AndRejectsNonImages()
    {
        Assert.True(MessageAttachmentExtractor.IsImageAttachment(CreateAttachment("cover.PNG", "https://cdn.discordapp.com/1.png", null)));
        Assert.True(MessageAttachmentExtractor.IsImageAttachment(CreateAttachment("anim.gifv", "https://cdn.discordapp.com/1.gifv", null)));
        Assert.True(MessageAttachmentExtractor.IsImageAttachment(CreateAttachment("modern.avif", "https://cdn.discordapp.com/1.avif", null)));
        Assert.True(MessageAttachmentExtractor.IsImageAttachment(CreateAttachment("noext", "https://cdn.discordapp.com/noext", "image/webp")));
        Assert.False(MessageAttachmentExtractor.IsImageAttachment(CreateAttachment("card.json", "https://cdn.discordapp.com/card.json", "application/json")));
        Assert.False(MessageAttachmentExtractor.IsImageAttachment(CreateAttachment("readme.txt", "https://cdn.discordapp.com/readme.txt", "text/plain")));
    }

    [Fact]
    public void ExtractImageUrls_NullMessageReturnsEmpty()
    {
        Assert.Empty(MessageAttachmentExtractor.ExtractImageUrls(null));
    }

    [Fact]
    public void ExtractImageUrls_HandlesNullThumbnailGifv_PrefersProxyUrl_FallsBackToUrl_AndDeduplicates()
    {
        var attachments = new List<IAttachment>
        {
            CreateAttachment("cover.png", "https://cdn.discordapp.com/attachments/1/10/cover.png", "image/png"),
            CreateAttachment("dup.png", "https://cdn.discordapp.com/attachments/1/10/cover.png", "image/png"),
            CreateAttachment("card.json", "https://cdn.discordapp.com/attachments/1/11/card.json", "application/json"),
            CreateAttachment("blob", "https://cdn.discordapp.com/attachments/1/12/blob", "image/jpeg"),
        };

        var embeds = new List<IEmbed>
        {
            // Bug regression: Gifv without Thumbnail must NOT throw or add null
            CreateEmbed(EmbedType.Gifv, thumbnail: null),
            // Prefer ProxyUrl over raw Url
            CreateEmbed(EmbedType.Image, CreateThumbnail("https://external.example/a.png", "https://images-ext-1.discordapp.net/external/abc/a.png")),
            // Fall back to Url when ProxyUrl is empty/whitespace
            CreateEmbed(EmbedType.Gifv, CreateThumbnail("https://external.example/b.gif", "   ")),
            // Duplicate of earlier attachment/proxy URL ignored
            CreateEmbed(EmbedType.Image, CreateThumbnail("https://ignored.example/dup.png", "https://images-ext-1.discordapp.net/external/abc/a.png")),
            // Non-image embed ignored
            CreateEmbed(EmbedType.Link, CreateThumbnail("https://external.example/link.png", "https://images-ext-1.discordapp.net/external/link.png")),
        };

        var message = CreateMessage(attachments, embeds);
        var urls = MessageAttachmentExtractor.ExtractImageUrls(message);

        Assert.Equal(
            [
                "https://cdn.discordapp.com/attachments/1/10/cover.png",
                "https://cdn.discordapp.com/attachments/1/12/blob",
                "https://images-ext-1.discordapp.net/external/abc/a.png",
                "https://external.example/b.gif",
            ],
            urls);
    }

    private static EmbedThumbnail CreateThumbnail(string url, string proxyUrl)
    {
        var ctor = typeof(EmbedThumbnail).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            types: [typeof(string), typeof(string), typeof(int?), typeof(int?)],
            modifiers: null)
            ?? throw new InvalidOperationException("EmbedThumbnail internal constructor not found.");

        return (EmbedThumbnail)ctor.Invoke([url, proxyUrl, 100, 100]);
    }

    private static IAttachment CreateAttachment(string filename, string url, string? contentType) =>
        StubProxy<IAttachment>.Create(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [nameof(IAttachment.Filename)] = filename,
            [nameof(IAttachment.Url)] = url,
            [nameof(IAttachment.ContentType)] = contentType,
        });

    private static IEmbed CreateEmbed(EmbedType type, EmbedThumbnail? thumbnail) =>
        StubProxy<IEmbed>.Create(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [nameof(IEmbed.Type)] = type,
            [nameof(IEmbed.Thumbnail)] = thumbnail,
            [nameof(IEmbed.Fields)] = ImmutableArray<EmbedField>.Empty,
        });

    private static IMessage CreateMessage(IReadOnlyCollection<IAttachment> attachments, IReadOnlyCollection<IEmbed> embeds) =>
        StubProxy<IMessage>.Create(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [nameof(IMessage.Attachments)] = attachments,
            [nameof(IMessage.Embeds)] = embeds,
        });

    private class StubProxy<T> : DispatchProxy where T : class
    {
        private Dictionary<string, object?> _values = new(StringComparer.Ordinal);

        public static T Create(Dictionary<string, object?> values)
        {
            var proxy = Create<T, StubProxy<T>>();
            ((StubProxy<T>)(object)proxy)._values = values;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is not null && targetMethod.Name.StartsWith("get_", StringComparison.Ordinal))
            {
                var propName = targetMethod.Name[4..];
                if (_values.TryGetValue(propName, out var value))
                {
                    return value;
                }
            }

            if (targetMethod is not null && targetMethod.ReturnType.IsValueType)
            {
                return Activator.CreateInstance(targetMethod.ReturnType);
            }

            return null;
        }
    }
}
