using System.Text.Json;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class DetectionAndCacheTests
{
    private const ulong GuildId = 10001;
    private const ulong ForumId = 20001;

    [Fact]
    public void MessageAnalyzer_DistinguishesSubstantiveMedia_Gif_Sticker_AndEmoji()
    {
        var t0 = DateTimeOffset.UtcNow;

        // 1. 纯非 GIF 图片附件（角色卡/截图）-> 实质内容，非低信息量，StrictKey 为 null
        var png = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 1,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "",
            Attachments = [new RawAttachmentInfo("image/png", "card.png")],
        });
        Assert.True(png.HasSubstantiveMedia);
        Assert.False(png.IsLowInformation);
        Assert.Null(png.StrictKey);
        Assert.Equal("实质附件x1", png.MediaSummary);

        // 2. 转发消息快照 -> 实质内容
        var forwarded = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 2,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "",
            HasForwardedSnapshots = true,
        });
        Assert.True(forwarded.HasSubstantiveMedia);
        Assert.False(forwarded.IsLowInformation);
        Assert.Null(forwarded.StrictKey);
        Assert.Equal("转发消息", forwarded.MediaSummary);

        // 3. GIF 附件（image/gif 或 .gif 扩展名）-> 低信息量，不是实质媒体
        var gifAtt = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 31,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "",
            Attachments = [new RawAttachmentInfo("image/gif", "dance.gif")],
        });
        Assert.False(gifAtt.HasSubstantiveMedia);
        Assert.True(gifAtt.IsLowInformation);
        Assert.Equal("GIFx1", gifAtt.MediaSummary);

        var gifExtOnly = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 32,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "",
            Attachments = [new RawAttachmentInfo(null, "ANIM.GIF")],
        });
        Assert.False(gifExtOnly.HasSubstantiveMedia);
        Assert.True(gifExtOnly.IsLowInformation);

        // 4. Klipy / Tenor / Giphy GIF 链接 -> 纯 GIF，低信息量
        foreach (var gifUrl in new[]
        {
            "https://klipy.com/gifs/besito-catlove-2",
            "https://tenor.com/view/cat-dance-12345",
            "https://media.giphy.com/media/abc123/giphy.gif",
        })
        {
            var gifMsg = MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 3,
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ThreadId = 100,
                AuthorId = 10,
                CreatedAt = t0,
                Content = gifUrl,
            });
            Assert.False(gifMsg.HasSubstantiveMedia);
            Assert.True(gifMsg.IsLowInformation);
            Assert.Equal(0, gifMsg.VisibleCharCount);
        }

        // 5. ZWJ 复合 emoji + 肤色修饰符 + 标点 -> 有效字数 0
        var complexEmoji = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 33,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "❤️‍🔥👍🏽！！！……   ",
        });
        Assert.Equal(0, complexEmoji.VisibleCharCount);
        Assert.True(complexEmoji.IsLowInformation);

        // 6. 自定义表情 + 全角转半角 + 大小写归一化 -> StrictKey 一致
        var customEmojiA = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 4,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "<:Boost:1395280132754636841>   ",
        });
        Assert.True(customEmojiA.IsLowInformation);
        Assert.Equal(0, customEmojiA.VisibleCharCount);
        Assert.Equal(":boost:", customEmojiA.StrictKey);

        var fullWidthUpper = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 41,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "　ＵＰ　",
        });
        var halfWidthLower = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 42,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "up",
        });
        Assert.Equal(halfWidthLower.StrictKey, fullWidthUpper.StrictKey);

        // 7. 纯贴纸 -> StrictKey 保留贴纸 ID；超长正文正确截断
        var sticker = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 5,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "",
            StickerIds = [998877, 112233],
        });
        Assert.True(sticker.IsLowInformation);
        Assert.Equal("sticker:112233,998877", sticker.StrictKey);

        var longText = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 51,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = new string('字', 800),
        });
        Assert.Equal(500, longText.Content.Length);
        Assert.Equal(256, longText.StrictKey!.Length);

        // 8. 自己回复自己不豁免，回复他人豁免
        var selfReply = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 6,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "顶",
            ReferencedMessageId = 4,
            ReferencedAuthorId = 10,
        });
        Assert.False(selfReply.IsReplyToOther);

        var otherReply = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = 7,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = 100,
            AuthorId = 10,
            CreatedAt = t0,
            Content = "谢谢",
            ReferencedMessageId = 4,
            ReferencedAuthorId = 99,
        });
        Assert.True(otherReply.IsReplyToOther);
    }

    [Fact]
    public async Task ForumMessageCache_HandlesDuplicateId_ContextAround_UpdateOwner_AndPrune()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var now = DateTimeOffset.UtcNow;
            var meta = MakeMeta(threadId: 300, ownerId: 0);

            // 写入旧消息（26h 前）与 10 条近期消息
            RecordAndEvaluate(harness, meta, thresholds, 301, 10, "超过保留期的老消息", now.AddHours(-26));
            for (var i = 1; i <= 10; i++)
            {
                RecordAndEvaluate(harness, meta, thresholds, (ulong)(310 + i), 10, $"消息序号{i}正文内容", now.AddMinutes(-20 + i));
            }

            // 同 MessageId 重复写入应幂等去重
            RecordAndEvaluate(harness, meta, thresholds, 315, 10, "重复覆盖尝试", now.AddMinutes(-15));
            Assert.Equal(11, harness.Cache.GetThreadMessages(GuildId, 300).Count);
            Assert.Equal("消息序号5正文内容", harness.Cache.GetMessage(GuildId, 315)!.Content);

            // 围绕中间消息 315 取 4 条上下文
            var slice = harness.Cache.GetThreadContextAround(GuildId, 300, aroundMessageId: 315, limit: 4);
            Assert.Equal(4, slice.Count);
            Assert.Contains(slice, m => m.MessageId == 315);

            // REST 补齐 OwnerId
            harness.Cache.UpdateThreadOwner(GuildId, 300, 9999);
            Assert.Equal(9999UL, harness.Cache.GetThreadMeta(GuildId, 300)!.OwnerId);

            // Prune 清理超过 25h 的 301
            var pruned = harness.Cache.Prune(now);
            Assert.Equal(1, pruned);
            Assert.Null(harness.Cache.GetMessage(GuildId, 301));
            Assert.Equal(10, harness.Cache.GetThreadMessages(GuildId, 300).Count);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task NonOpSameThreadRepeat_RespectsBreaks_TimeWindow_StarterAndReplyExemptions()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;
            var meta = MakeMeta(threadId: 500, ownerId: 999);

            // 首楼消息（MessageId == ThreadId）不触发
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 500, 10, "顶", t0));

            // 1. 他人插话打断游程
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 501, 10, "<:kaifan:123>", t0));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 502, 10, "<:kaifan:123>", t0.AddSeconds(10)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 503, 20, "正常对话回复一下", t0.AddSeconds(20)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 504, 10, "<:kaifan:123>", t0.AddSeconds(30)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 505, 10, "<:kaifan:123>", t0.AddSeconds(40)));

            // 2. 同一作者发了一条不同内容也应打断连续相同 strict_key
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 506, 10, "换一句正常话测试打断", t0.AddSeconds(50)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 507, 10, "<:kaifan:123>", t0.AddSeconds(60)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 508, 10, "<:kaifan:123>", t0.AddSeconds(70)));

            // 3. Reply 他人消息豁免（不触发）
            var replyMsg = MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 509,
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ThreadId = 500,
                AuthorId = 10,
                AuthorDisplayName = "User-10",
                CreatedAt = t0.AddSeconds(75),
                Content = "<:kaifan:123>",
                ReferencedMessageId = 503,
                ReferencedAuthorId = 20,
            });
            var recordedReply = harness.Cache.RecordMessage(replyMsg, meta, thresholds);
            Assert.Null(harness.Engine.EvaluateOnMessage(recordedReply, meta, thresholds));

            // 4. 超过 1 小时滑窗不再与之前的 2 条合并
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 510, 10, "<:kaifan:123>", t0.AddMinutes(90)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 511, 10, "<:kaifan:123>", t0.AddMinutes(91)));

            // 第 3 条连续相同 -> 触发
            var trigger = RecordAndEvaluate(harness, meta, thresholds, 512, 10, "<:kaifan:123>", t0.AddMinutes(92));
            Assert.NotNull(trigger);
            Assert.False(trigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.NonOpSameThreadRepeat, trigger.MatchedRules);
            Assert.Equal([510UL, 511UL, 512UL], trigger.EvidenceMessageIds);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task NonOpCrossThreadSweep_Respects10MinWindow_ExcludesOwnOpThreads_AndTriggersOn4Threads()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;

            // 15 分钟前发的一条应滑出 10 分钟窗口
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(600, 900), thresholds, 700, 10, "顶", t0.AddMinutes(-15)));
            // 自己当 OP 的帖不计入非 OP 跨贴扫楼
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(699, 10), thresholds, 799, 10, "顶", t0));

            Assert.Null(RecordAndEvaluate(harness, MakeMeta(601, 901), thresholds, 701, 10, "顶", t0));
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(602, 902), thresholds, 702, 10, "dd", t0.AddMinutes(1)));
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(603, 903), thresholds, 703, 10, "👍", t0.AddMinutes(2)));
            // 同贴 603 再发一次不增加不同帖子数
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(603, 903), thresholds, 704, 10, "好", t0.AddMinutes(3)));

            var trigger = RecordAndEvaluate(harness, MakeMeta(604, 904), thresholds, 705, 10, "拿卡", t0.AddMinutes(4));
            Assert.NotNull(trigger);
            Assert.False(trigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.NonOpCrossThreadSweep, trigger.MatchedRules);
            Assert.Equal(4, trigger.InvolvedThreadIds.Count);
            Assert.DoesNotContain(600UL, trigger.InvolvedThreadIds);
            Assert.DoesNotContain(699UL, trigger.InvolvedThreadIds);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OpSelfBump_Merges2MinBursts_RetroactivelyRevokesSplitLongText_AndRespects10MinOtherExempt()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;
            var meta1 = MakeMeta(801, ownerId: 42);
            var meta2 = MakeMeta(802, ownerId: 42);

            // 分段打字：20秒内连发 "好" + "看" + "更新内容" -> 拼接后 >= 5字，撤销前两条的低信息量
            Assert.Null(RecordAndEvaluate(harness, meta1, thresholds, 810, 42, "好", t0));
            Assert.Null(RecordAndEvaluate(harness, meta1, thresholds, 811, 42, "看", t0.AddSeconds(10)));
            Assert.Null(RecordAndEvaluate(harness, meta1, thresholds, 812, 42, "更新内容", t0.AddSeconds(20)));
            Assert.False(harness.Cache.GetMessage(GuildId, 810)!.IsEffectiveLowInfo);

            // 他人回帖 3 分钟后 OP 回一个短表情 -> 10m 内对话豁免，不计自顶
            Assert.Null(RecordAndEvaluate(harness, meta1, thresholds, 813, 77, "老师好强！", t0.AddMinutes(5)));
            Assert.Null(RecordAndEvaluate(harness, meta1, thresholds, 814, 42, "谢谢", t0.AddMinutes(8)));

            // 过 20 分钟冷场后开始跨两帖自顶：5 次独立自顶（其中一次 2 分钟内连发 2 条应合并为 1 次）
            Assert.Null(RecordAndEvaluate(harness, meta1, thresholds, 820, 42, "up", t0.AddMinutes(30)));
            Assert.Null(RecordAndEvaluate(harness, meta1, thresholds, 821, 42, "up", t0.AddMinutes(31))); // 合并为第1次
            Assert.Null(RecordAndEvaluate(harness, meta2, thresholds, 822, 42, "顶", t0.AddMinutes(40)));  // 第2次
            Assert.Null(RecordAndEvaluate(harness, meta1, thresholds, 823, 42, "顶", t0.AddMinutes(50)));  // 第3次
            Assert.Null(RecordAndEvaluate(harness, meta2, thresholds, 824, 42, "顶", t0.AddMinutes(60)));  // 第4次

            var trigger = RecordAndEvaluate(harness, meta1, thresholds, 825, 42, "顶", t0.AddMinutes(70)); // 第5次 -> 触发
            Assert.NotNull(trigger);
            Assert.True(trigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.OpHighFreqSelfBump, trigger.MatchedRules);
            Assert.Equal(2, trigger.InvolvedThreadIds.Count);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OpSelfBump_BurstWindowAnchorsAtFirstMessage_DoesNotChainIndefinitely()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;
            var meta = MakeMeta(820, ownerId: 42);
            var start = t0.AddMinutes(30);

            // 每 110 秒顶一次（单条均 ≤ 2 分钟间隔）：以 burst 首条为锚点，每 2 条构成 1 次 burst
            DetectionTrigger? lastTrigger = null;
            for (var i = 0; i < 9; i++)
            {
                var msgId = (ulong)(8300 + i);
                lastTrigger = RecordAndEvaluate(
                    harness,
                    meta,
                    thresholds,
                    msgId,
                    42,
                    "顶",
                    start.AddSeconds(i * 110));
                if (i < 8)
                {
                    Assert.Null(lastTrigger);
                }
            }

            // 第 9 条开启第 5 个 burst -> 触发，不会因连续间隔 < 2 分钟而永远合并成 1 次
            Assert.NotNull(lastTrigger);
            Assert.Contains(ModerationRuleKind.OpHighFreqSelfBump, lastTrigger.MatchedRules);
            Assert.Equal(5, lastTrigger.EvidenceMessageIds.Count);
            Assert.Contains("5 次", lastTrigger.Summary);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SameThreadBurstRevocation_AnchorsAtFirstMessage_DoesNotChainAcrossWindow()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;
            var meta = MakeMeta(821, ownerId: 42);

            // 首条 00:00；第二条 01:00 仍在 2 分钟内（burst 合并 4 字 < 5，不撤销）
            // 第三条 02:05 已超出首条锚定的 2 分钟窗口，另起新 burst（仅 2 字 < 5），不应把三条串联成 6 字后全部撤销
            RecordAndEvaluate(harness, meta, thresholds, 8401, 77, "好好", t0);
            RecordAndEvaluate(harness, meta, thresholds, 8402, 77, "看看", t0.AddMinutes(1));
            RecordAndEvaluate(harness, meta, thresholds, 8403, 77, "呀呀", t0.AddMinutes(2).AddSeconds(5));

            Assert.False(harness.Cache.GetMessage(GuildId, 8401)!.IsLowInfoRevokedByBurst);
            Assert.False(harness.Cache.GetMessage(GuildId, 8402)!.IsLowInfoRevokedByBurst);
            Assert.False(harness.Cache.GetMessage(GuildId, 8403)!.IsLowInfoRevokedByBurst);
            Assert.True(harness.Cache.GetMessage(GuildId, 8401)!.IsEffectiveLowInfo);
            Assert.True(harness.Cache.GetMessage(GuildId, 8402)!.IsEffectiveLowInfo);
            Assert.True(harness.Cache.GetMessage(GuildId, 8403)!.IsEffectiveLowInfo);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OpSelfBump_MergesForumsInSameCategory_ButCountsCategoriesIndependently()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;

            const ulong categoryA = 30001UL;
            const ulong categoryB = 30002UL;
            const ulong forumA1 = 40001UL;
            const ulong forumA2 = 40002UL;
            const ulong forumB1 = 40003UL;

            var metaA1 = MakeMeta(1101, ownerId: 42, categoryId: categoryA, forumChannelId: forumA1);
            var metaA2 = MakeMeta(1102, ownerId: 42, categoryId: categoryA, forumChannelId: forumA2);
            var metaB = MakeMeta(1103, ownerId: 42, categoryId: categoryB, forumChannelId: forumB1);

            // 大分区 A 下跨 2 个论坛累计 4 次（同分类内应合并）
            Assert.Null(RecordAndEvaluate(harness, metaA1, thresholds, 2101, 42, "up", t0.AddMinutes(30)));
            Assert.Null(RecordAndEvaluate(harness, metaA2, thresholds, 2102, 42, "up", t0.AddMinutes(40)));
            Assert.Null(RecordAndEvaluate(harness, metaA1, thresholds, 2103, 42, "up", t0.AddMinutes(50)));
            Assert.Null(RecordAndEvaluate(harness, metaA2, thresholds, 2104, 42, "up", t0.AddMinutes(60)));

            // 大分区 B 第 1 次：即使所有分类合计已达 5，也不能跨分类触发
            Assert.Null(RecordAndEvaluate(harness, metaB, thresholds, 2105, 42, "up", t0.AddMinutes(70)));

            // 大分区 A 第 5 次：仅统计分类 A 名下帖子
            var triggerA = RecordAndEvaluate(harness, metaA1, thresholds, 2106, 42, "up", t0.AddMinutes(80));
            Assert.NotNull(triggerA);
            Assert.Contains(ModerationRuleKind.OpHighFreqSelfBump, triggerA.MatchedRules);
            Assert.Equal(2, triggerA.InvolvedThreadIds.Count);
            Assert.Contains(1101UL, triggerA.InvolvedThreadIds);
            Assert.Contains(1102UL, triggerA.InvolvedThreadIds);
            Assert.DoesNotContain(1103UL, triggerA.InvolvedThreadIds);
            Assert.DoesNotContain(2105UL, triggerA.EvidenceMessageIds);
            Assert.Contains("同一大分区", triggerA.Summary);

            // 大分区 B 继续累计到 5 次：只含 B 分类下的帖子，不受 A 分类影响
            Assert.Null(RecordAndEvaluate(harness, metaB, thresholds, 2107, 42, "up", t0.AddMinutes(90)));
            Assert.Null(RecordAndEvaluate(harness, metaB, thresholds, 2108, 42, "up", t0.AddMinutes(100)));
            Assert.Null(RecordAndEvaluate(harness, metaB, thresholds, 2109, 42, "up", t0.AddMinutes(110)));
            var triggerB = RecordAndEvaluate(harness, metaB, thresholds, 2110, 42, "up", t0.AddMinutes(120));
            Assert.NotNull(triggerB);
            Assert.Equal([1103UL], triggerB.InvolvedThreadIds);
            Assert.DoesNotContain(2106UL, triggerB.EvidenceMessageIds);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OpGhostBump_ExcludesModeratorOldDeleteAndRecovered_AcceptsUnknownActor_AndSurvivesRestart()
    {
        var dir = CreateTempDir();
        try
        {
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;
            var meta = MakeMeta(900, ownerId: 55);
            var auditor = new StubDeleteAuditor();

            await using (var h1 = CreateCacheHarness(dir, auditor))
            {
                // 情况 A：管理员删帖 -> 不计
                RecordAndEvaluate(h1, meta, thresholds, 901, 55, "顶", t0);
                auditor.NextResult = DeleteActorKind.Moderator;
                await h1.GhostTracker.HandleMessageDeletedAsync(GuildId, 901, t0.AddSeconds(10), thresholds, CancellationToken.None);

                // 情况 B：发后超过 30 分钟才删除 -> 不计幽灵顶帖
                RecordAndEvaluate(h1, meta, thresholds, 9011, 55, "顶", t0.AddMinutes(-40));
                auditor.NextResult = DeleteActorKind.Self;
                await h1.GhostTracker.HandleMessageDeletedAsync(GuildId, 9011, t0, thresholds, CancellationToken.None);

                // 情况 C：OP 自删，但 5 分钟后补发实质内容 -> 自动取消观察
                RecordAndEvaluate(h1, meta, thresholds, 902, 55, "错发了", t0.AddMinutes(1));
                await h1.GhostTracker.HandleMessageDeletedAsync(GuildId, 902, t0.AddMinutes(2), thresholds, CancellationToken.None);
                RecordAndEvaluate(h1, meta, thresholds, 903, 55, "这里是补发的完整更新说明文档", t0.AddMinutes(5));

                // 情况 D：第 1 次幽灵顶帖（缺 ViewAuditLog 降级为 Unknown，依然应观察并计次）
                RecordAndEvaluate(h1, meta, thresholds, 904, 55, ".", t0.AddMinutes(10));
                auditor.NextResult = DeleteActorKind.Unknown;
                await h1.GhostTracker.HandleMessageDeletedAsync(GuildId, 904, t0.AddMinutes(10).AddSeconds(5), thresholds, CancellationToken.None);

                // 情况 E：第 2 次幽灵顶帖（明确自删）-> 落盘模拟重启
                RecordAndEvaluate(h1, meta, thresholds, 905, 55, ".", t0.AddMinutes(12));
                auditor.NextResult = DeleteActorKind.Self;
                await h1.GhostTracker.HandleMessageDeletedAsync(GuildId, 905, t0.AddMinutes(12).AddSeconds(8), thresholds, CancellationToken.None);

                await h1.Cache.SaveAndFlushAsync(force: true);
            }

            // 模拟重启后从磁盘重载缓存，并推进时钟过 10 分钟截止期
            await using var h2 = CreateCacheHarness(dir, auditor);
            var triggers = h2.GhostTracker.ProcessDueChecks(t0.AddMinutes(30), _ => thresholds);

            var trigger = Assert.Single(triggers);
            Assert.True(trigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.OpGhostBump, trigger.MatchedRules);
            Assert.Equal([904UL, 905UL], trigger.EvidenceMessageIds);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task NonOpShortLivedLowInfoDelete_ResolvesAuditActor_SoModeratorDeletesCanBeExcluded()
    {
        var dir = CreateTempDir();
        try
        {
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;
            var meta = MakeMeta(960, ownerId: 55);
            var auditor = new StubDeleteAuditor();
            await using var harness = CreateCacheHarness(dir, auditor);

            // 非 OP、10 秒内删除的低信息量消息 -> 应查 Audit Log 并记录 Self
            RecordAndEvaluate(harness, meta, thresholds, 9601, 66, "😋", t0);
            auditor.NextResult = DeleteActorKind.Self;
            await harness.GhostTracker.HandleMessageDeletedAsync(GuildId, 9601, t0.AddSeconds(4), thresholds, CancellationToken.None);
            Assert.Equal(DeleteActorKind.Self, harness.Cache.GetMessage(GuildId, 9601)!.DeleteActorKind);
            Assert.Equal(1, auditor.CallCount);

            // 同样条件下 Audit Log 命中管理员删除 -> 记录 Moderator
            RecordAndEvaluate(harness, meta, thresholds, 9602, 66, "😋", t0.AddMinutes(1));
            auditor.NextResult = DeleteActorKind.Moderator;
            await harness.GhostTracker.HandleMessageDeletedAsync(GuildId, 9602, t0.AddMinutes(1).AddSeconds(4), thresholds, CancellationToken.None);
            Assert.Equal(DeleteActorKind.Moderator, harness.Cache.GetMessage(GuildId, 9602)!.DeleteActorKind);
            Assert.Equal(2, auditor.CallCount);

            // 超过 10 秒才删除的非 OP 消息不额外查 Audit Log，继续 Unknown
            RecordAndEvaluate(harness, meta, thresholds, 9603, 66, "😋", t0.AddMinutes(2));
            await harness.GhostTracker.HandleMessageDeletedAsync(GuildId, 9603, t0.AddMinutes(2).AddSeconds(20), thresholds, CancellationToken.None);
            Assert.Equal(DeleteActorKind.Unknown, harness.Cache.GetMessage(GuildId, 9603)!.DeleteActorKind);
            Assert.Equal(2, auditor.CallCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ExemptAuthor_RecordedInCacheForConversationAndAiContext_NeverTriggersRulesOrGhostBump()
    {
        var dir = CreateTempDir();
        try
        {
            var auditor = new StubDeleteAuditor();
            await using var harness = CreateCacheHarness(dir, auditor);
            var thresholds = new RuleThresholds { OpSelfBumpMinCount = 2 };
            var t0 = DateTimeOffset.UtcNow;
            var meta = MakeMeta(threadId: 950, ownerId: 55);
            var staffOpMeta = MakeMeta(threadId: 951, ownerId: 88);

            // 1. 管理员（豁免身份组）插话应打断普通用户的同贴连刷，且自身连刷绝不触发
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9501, 10, "<:kaifan:1>", t0));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9502, 10, "<:kaifan:1>", t0.AddSeconds(10)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9503, 88, "请勿刷屏", t0.AddSeconds(20), isExemptAuthor: true));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9504, 10, "<:kaifan:1>", t0.AddSeconds(30)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9505, 10, "<:kaifan:1>", t0.AddSeconds(40)));

            // 2. 管理员在 OP 帖子里回复，OP 3 分钟后短回复应享受 10m 对话豁免（不计自顶）
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9506, 88, "这个排版建议调整一下", t0.AddMinutes(5), isExemptAuthor: true));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9507, 55, "好的", t0.AddMinutes(8)));
            // 再过 20 分钟冷场自顶 1 次 -> 仅累计 1 次（阈值 2），不触发
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9508, 55, "up", t0.AddMinutes(30)));

            // 3. 管理员作为自己帖子的 OP 连发低信息量且秒删 -> 不触发自顶、不调用 AuditLog、不记幽灵顶帖，但缓存仍标记 DeletedAt
            Assert.Null(RecordAndEvaluate(harness, staffOpMeta, thresholds, 9511, 88, "顶", t0, isExemptAuthor: true));
            Assert.Null(RecordAndEvaluate(harness, staffOpMeta, thresholds, 9512, 88, "顶", t0.AddMinutes(5), isExemptAuthor: true));
            Assert.Null(RecordAndEvaluate(harness, staffOpMeta, thresholds, 9513, 88, "顶", t0.AddMinutes(10), isExemptAuthor: true));

            await harness.GhostTracker.HandleMessageDeletedAsync(GuildId, 9511, t0.AddSeconds(5), thresholds, CancellationToken.None);
            await harness.GhostTracker.HandleMessageDeletedAsync(GuildId, 9512, t0.AddMinutes(5).AddSeconds(5), thresholds, CancellationToken.None);

            Assert.Equal(0, auditor.CallCount);
            Assert.NotNull(harness.Cache.GetMessage(GuildId, 9511)!.DeletedAt);
            Assert.Empty(harness.GhostTracker.ProcessDueChecks(t0.AddMinutes(30), _ => thresholds));

            // 4. AI 工具 get_thread_context 能看到管理员发言并标注「管理/豁免」
            var toolLogger = new LoggerBuilder().SetLoggerName($"ToolTest-{Guid.NewGuid():N}").Build();
            try
            {
                await using var ledgerStore = new DocumentStore<ViolationLedgerDocument>(
                    "ExemptToolLedger",
                    ModerationJsonContext.Relaxed.ViolationLedgerDocument,
                    _ => { },
                    true,
                    dir);
                await using var ledger = new ViolationLedgerService(toolLogger, ledgerStore);
                var tools = ModerationTriageTools.BuildForGuild(GuildId, suspectUserId: 55, cleanResetDays: 7, harness.Cache, ledger);
                var getContext = tools.Single(t => t.Name == "get_thread_context");
                using var argsDoc = JsonDocument.Parse("""{"thread_id":950,"limit":20}""");
                var rawJson = await getContext.ExecuteAsync(argsDoc.RootElement, CancellationToken.None);
                var parsed = JsonSerializer.Deserialize(rawJson, ModerationJsonContext.Relaxed.GetThreadContextResult)!;

                var staffItem = Assert.Single(parsed.Messages, m => m.MessageId == 9506);
                Assert.Equal("管理/豁免", staffItem.RoleTag);
            }
            finally
            {
                if (toolLogger is IAsyncDisposable disposableLogger)
                {
                    await disposableLogger.DisposeAsync();
                }
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ConfigModel_ValidatesTemplateFile_LoopbackRpc_AndThresholdBounds()
    {
        // 1. 直接加载构建输出里的 appsettings.template.json，验证新共享配置结构与模板零漂移
        var templatePath = Path.Combine(AppContext.BaseDirectory, "appsettings.template.json");
        Assert.True(File.Exists(templatePath), $"未找到模板文件: {templatePath}");

        var logger = new LoggerBuilder().SetLoggerName($"CfgTest-{Guid.NewGuid():N}").Build();
        try
        {
            var loader = new ConfigLoader<ModerationConfig>(logger, templatePath);
            Assert.False(loader.Value.HealthConfig.Enabled);
            Assert.Equal("127.0.0.1", loader.Value.HealthConfig.Host);
            Assert.Equal(52000, loader.Value.HealthConfig.Port);
            Assert.True(loader.Value.AiConfig.Enabled);
            Assert.Equal(300, loader.Value.AiConfig.RequestTimeoutSeconds);
            Assert.True(loader.Value.RpcConfig.TryGetRemote("Archive", out var archiveRpc));
            Assert.Equal(new Uri("http://127.0.0.1:52002/"), archiveRpc.BuildBaseAddress());
            Assert.NotNull(loader.Value.RpcConfig.Local);
            Assert.False(loader.Value.RpcConfig.Local!.Enabled);
            Assert.Single(loader.Value.GuildConfigs);
        }
        finally
        {
            if (logger is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }

        // 2. 非环回 RPC / 非法 Effort / 空模型 / 越界阈值均报错
        var bad = new ModerationConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [1],
                PrimaryMaintainerId = 0,
                LogChannelId = 0,
            },
            AiConfig = new AiConfig
            {
                ReasoningEffort = "InvalidEffort",
                DefaultModel = "",
            },
            RpcConfig = new RpcConfig
            {
                Remote = new Dictionary<string, RemoteRpcTargetConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Archive"] = new()
                    {
                        Host = "example.com",
                        Port = 52002,
                    },
                },
            },
            GuildConfigs = new Dictionary<ulong, GuildConfig>
            {
                [GuildId] = new()
                {
                    ReviewChannelId = 100,
                    Thresholds = new RuleThresholds
                    {
                        MinSubstantiveChars = 0,
                        CleanResetDays = 999,
                    },
                },
            },
        };

        var errors = ConfigLoader<ModerationConfig>.Validate(bad);
        Assert.Contains(errors, e => e.Contains("RpcConfig.Remote[Archive].Host"));
        Assert.Contains(errors, e => e.Contains("AiConfig.ReasoningEffort"));
        Assert.Contains(errors, e => e.Contains("AiConfig.DefaultModel"));
        Assert.Contains(errors, e => e.Contains("MinSubstantiveChars"));
        Assert.Contains(errors, e => e.Contains("CleanResetDays"));
    }

    private static DetectionTrigger? RecordAndEvaluate(
        CacheHarness harness,
        CachedThreadMeta meta,
        RuleThresholds thresholds,
        ulong messageId,
        ulong authorId,
        string content,
        DateTimeOffset createdAt,
        bool isExemptAuthor = false)
    {
        var analyzed = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = messageId,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = meta.ThreadId,
            AuthorId = authorId,
            AuthorDisplayName = $"User-{authorId}",
            CreatedAt = createdAt,
            Content = content,
            IsExemptAuthor = isExemptAuthor,
        }, thresholds.MinSubstantiveChars);

        var recorded = harness.Cache.RecordMessage(analyzed, meta, thresholds);
        return harness.Engine.EvaluateOnMessage(recorded, meta, thresholds);
    }

    private static CachedThreadMeta MakeMeta(
        ulong threadId,
        ulong ownerId,
        ulong? categoryId = null,
        ulong? forumChannelId = null) => new()
    {
        ThreadId = threadId,
        GuildId = GuildId,
        ForumChannelId = forumChannelId ?? ForumId,
        CategoryId = categoryId ?? 0,
        ForumName = "测试论坛",
        Title = $"帖子-{threadId}",
        OwnerId = ownerId,
        CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static CacheHarness CreateCacheHarness(string dir, IGhostDeleteAuditor? auditor = null)
    {
        var logger = new LoggerBuilder().SetLoggerName($"ModTest-{Guid.NewGuid():N}").Build();
        var store = new DocumentStore<MessageWindowDocument>(
            documentName: "MessageWindow",
            typeInfo: ModerationJsonContext.Relaxed.MessageWindowDocument,
            logError: ex => logger.Error(ex, "store error"),
            allowCorruptRebuild: true,
            storageDirectory: dir);
        var cache = new ForumMessageCache(logger, store);
        var engine = new RuleDetectionEngine(cache);
        var tracker = new GhostBumpTracker(logger, cache, engine, auditor ?? new StubDeleteAuditor());
        return new CacheHarness(logger, store, cache, engine, tracker);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lunarium-mod-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class StubDeleteAuditor : IGhostDeleteAuditor
    {
        public DeleteActorKind NextResult { get; set; } = DeleteActorKind.Self;
        public int CallCount { get; private set; }

        public Task<DeleteActorKind> ResolveDeleteActorAsync(
            ulong guildId,
            ulong threadId,
            ulong authorId,
            DateTimeOffset deletedAt,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(NextResult);
        }
    }

    private sealed class CacheHarness(
        ILogger logger,
        DocumentStore<MessageWindowDocument> store,
        ForumMessageCache cache,
        RuleDetectionEngine engine,
        GhostBumpTracker ghostTracker) : IAsyncDisposable
    {
        public ForumMessageCache Cache { get; } = cache;
        public RuleDetectionEngine Engine { get; } = engine;
        public GhostBumpTracker GhostTracker { get; } = ghostTracker;

        public async ValueTask DisposeAsync()
        {
            await Cache.DisposeAsync();
            await store.DisposeAsync();
            if (logger is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }
}
