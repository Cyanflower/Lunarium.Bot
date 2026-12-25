using System.IO.Compression;
using System.Text;

using Lunarium.Bot.Ticket.Model;
using Lunarium.Bot.Ticket.Tests.TestSupport;
using Lunarium.Bot.Ticket.TicketService;

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Lunarium.Bot.Ticket.Tests.TicketService;

public sealed class TicketArchiveAndResourceTests
{
    private static void WriteGradientPng(string path, int width = 256, int height = 256)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new Image<Rgba32>(width, height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // 平滑渐变确保无损 PNG 体积明显大于 JPEG(95)
                var r = (byte)Math.Clamp((int)(127.5 + 120.0 * Math.Sin(x * 0.04) * Math.Cos(y * 0.03)), 0, 255);
                var g = (byte)Math.Clamp((int)(127.5 + 120.0 * Math.Cos(x * 0.03 + y * 0.02)), 0, 255);
                var b = (byte)Math.Clamp((int)(127.5 + 120.0 * Math.Sin((x + y) * 0.025)), 0, 255);
                image[x, y] = new Rgba32(r, g, b, 255);
            }
        }

        image.SaveAsPng(path);
    }

    [Fact]
    public async Task TicketArchiveService_GeneratesHtmlZip_ConvertsAttachmentPng_KeepsStickerPng_AndPreservesAttachmentZip()
    {
        using var dir = new TempDirectory();
        var reporter = new RecordingTicketHealthReporter();
        var localData = new TicketLocalData(TestLoggers.Create("ArcData"), dir.Path, reporter);
        var service = new TicketArchiveService(TestLoggers.Create("ArcSvc"), localData);

        var ticket = new TicketData
        {
            Id = 21,
            GuildId = 100UL,
            TicketType = TicketType.Complaint,
            TicketCategory = TicketCategory.CopyrightInfringement,
            TicketCreator = new TicketCreator(200UL, "Alice", "alice"),
            Content = "举报内容",
            CreatedAt = new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero),
            LastUpdatedAt = new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero),
            ApproveInfo = new ApproveInfo(1UL, "Admin", "admin", new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero)),
            CloseInfo = new CloseInfo(1UL, "Admin", "admin", new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero)),
            ArchiveInfo = new ArchiveInfo(1UL, "Admin", "admin", new DateTimeOffset(2026, 12, 25, 5, 0, 0, TimeSpan.Zero)),
            TicketMessages =
            [
                new TicketMessage
                {
                    MessageId = 1001UL,
                    AuthorId = 200UL,
                    AuthorDisplayName = "Alice <Admin>",
                    Content = "请看 <script>alert(1)</script> 和 <@!200> 链接 https://example.com/test.",
                    SentAt = new DateTimeOffset(2026, 12, 25, 3, 1, 0, TimeSpan.Zero),
                    Attachments =
                    [
                        new TicketAttachment
                        {
                            FileName = "proof.png",
                            Url = "https://cdn.example.com/proof.png",
                            Size = 1024,
                            IsImage = true,
                            LocalPath = "attachment/0001-proof.png",
                        },
                        new TicketAttachment
                        {
                            FileName = "bundle.zip",
                            Url = "https://cdn.example.com/bundle.zip",
                            Size = 16,
                            IsImage = false,
                            LocalPath = "attachment/bundle.zip",
                        },
                    ],
                    Stickers =
                    [
                        new TicketSticker
                        {
                            Id = 55UL,
                            Name = "波浪贴纸",
                            Format = "png",
                            Url = "https://media.discordapp.net/stickers/55.png",
                            LocalPath = "attachment/sticker/55.png",
                        },
                    ],
                    Embeds =
                    [
                        new TicketEmbed
                        {
                            Title = "证据卡片",
                            Description = "Embed 说明",
                            Color = 0x336699,
                            Fields = [new TicketEmbedField { Name = "键", Value = "值", Inline = true }],
                        },
                    ],
                    Components =
                    [
                        new TicketComponent
                        {
                            Kind = "container",
                            Children =
                            [
                                new TicketComponent { Kind = "text", Text = "V2 正文" },
                                new TicketComponent { Kind = "button", Text = "查看" },
                                new TicketComponent { Kind = "divider" },
                            ],
                        },
                    ],
                    Forwards =
                    [
                        new TicketForward
                        {
                            AuthorDisplayName = "原作者",
                            Content = "转发正文",
                            SentAt = new DateTimeOffset(2026, 12, 25, 2, 30, 0, TimeSpan.Zero),
                        },
                    ],
                },
            ],
        };

        localData.Save(ticket);
        localData.MoveToArchive(ticket.Id);

        var attachmentDir = localData.GetAttachmentDirectory(ticket.Id);
        var proofPng = Path.Combine(attachmentDir, "0001-proof.png");
        var stickerPng = Path.Combine(attachmentDir, "sticker", "55.png");
        var uploadedZip = Path.Combine(attachmentDir, "bundle.zip");

        WriteGradientPng(proofPng);
        WriteGradientPng(stickerPng, 96, 96);
        File.WriteAllBytes(uploadedZip, [1, 2, 3, 4, 5, 6, 7, 8]);

        Assert.False(service.HasArchiveZip(ticket.Id));
        var zipPath = await service.EnsureArchiveZipAsync(ticket);
        Assert.True(service.HasArchiveZip(ticket.Id));
        Assert.True(File.Exists(proofPng)); // 磁盘上的 PNG 原件必须保持不变

        // 再次调用复用已生成的 zip
        var firstWrite = File.GetLastWriteTimeUtc(zipPath);
        Assert.Equal(zipPath, await service.EnsureArchiveZipAsync(ticket));
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(zipPath));

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entryNames = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("ticket.json", entryNames);
            Assert.Contains("index.html", entryNames);
            Assert.Contains("attachment/0001-proof.jpg", entryNames); // PNG 已转为 JPG
            Assert.DoesNotContain("attachment/0001-proof.png", entryNames);
            Assert.Contains("attachment/sticker/55.png", entryNames); // 贴纸保留 PNG 透明度
            Assert.Contains("attachment/bundle.zip", entryNames); // 用户上传的 zip 保留

            using var reader = new StreamReader(zip.GetEntry("index.html")!.Open(), Encoding.UTF8);
            var html = await reader.ReadToEndAsync();
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
            Assert.DoesNotContain("<script>alert(1)</script>", html);
            Assert.Contains("&lt;@200&gt;", html); // <@!200> 归一化为 <@200>
            Assert.Contains("<a href=\"https://example.com/test\"", html);
            Assert.Contains("attachment/0001-proof.jpg", html);
            Assert.Contains("证据卡片", html);
            Assert.Contains("V2 正文", html);
            Assert.Contains("转发正文", html);
        }

        // EnsureDatabaseZipAsync 排除根目录 zip，保留 attachment/bundle.zip
        var dbZipPath = await service.EnsureDatabaseZipAsync(ticket);
        using (var dbZip = ZipFile.OpenRead(dbZipPath))
        {
            var names = dbZip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("ticket.json", names);
            Assert.Contains("attachment/0001-proof.png", names);
            Assert.Contains("attachment/bundle.zip", names);
            Assert.DoesNotContain("archive.zip", names);
            Assert.DoesNotContain("database.zip", names);
        }
    }

    [Fact]
    public async Task TicketResourceDownloader_HelpersAndSsrfProtection_WorkAsExpected()
    {
        var urls = TicketResourceDownloader.ExtractImageUrls(
            "看图 https://cdn.example.com/a.png! 还有 https://cdn.example.com/b.webp, 忽略 https://example.com/page.html")
            .Select(u => u.AbsoluteUri)
            .ToList();
        Assert.Equal(["https://cdn.example.com/a.png", "https://cdn.example.com/b.webp"], urls);

        Assert.Equal(".png", TicketResourceDownloader.ExtensionFor("IMAGE/PNG"));
        Assert.Equal(".jpg", TicketResourceDownloader.ExtensionFor("image/jpeg"));
        Assert.Equal(string.Empty, TicketResourceDownloader.ExtensionFor("application/pdf"));

        Assert.True(TicketResourceDownloader.IsImageExtension(".png"));
        Assert.True(TicketResourceDownloader.IsImageExtension(".WEBP"));
        Assert.False(TicketResourceDownloader.IsImageExtension(".zip"));

        var hash1 = TicketResourceDownloader.ShortHash("https://example.com/x.png");
        var hash2 = TicketResourceDownloader.ShortHash("https://example.com/x.png");
        Assert.Equal(16, hash1.Length);
        Assert.Equal(hash1, hash2);

        var downloader = new TicketResourceDownloader(TestLoggers.Create("Dl"));
        Assert.Null(await downloader.DownloadAsync(new Uri("file:///etc/passwd"), 1024, requireImage: false));
        Assert.Null(await downloader.DownloadAsync(new Uri("http://127.0.0.1/secret.png"), 1024, requireImage: false));
        Assert.Null(await downloader.DownloadAsync(new Uri("http://10.0.0.1/internal.png"), 1024, requireImage: false));
        Assert.Null(await downloader.DownloadAsync(new Uri("http://192.168.1.1/router.png"), 1024, requireImage: false));
        Assert.Null(await downloader.DownloadAsync(new Uri("http://169.254.169.254/latest/meta-data/"), 1024, requireImage: false));
    }
}
