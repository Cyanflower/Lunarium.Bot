using System.Text.Json;
using Discord;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Bot.Proto.Health;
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

        // 3. GIF 附件 -> 低信息量，不是实质媒体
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

        // 6. 自定义表情 + 全角转半角 + 大小写归一化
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

        // 7. 自己回复自己不豁免，回复他人豁免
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
    public void CachedThreadMeta_GetEffectiveCreatedAt_PrefersExplicit_AndFallsBackToSnowflake()
    {
        var explicitTime = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var withExplicit = new CachedThreadMeta { ThreadId = 12345, CreatedAt = explicitTime };
        Assert.Equal(explicitTime, withExplicit.GetEffectiveCreatedAt());

        var realTime = new DateTimeOffset(2026, 11, 15, 8, 30, 0, TimeSpan.Zero);
        var snowflake = SnowflakeUtils.ToSnowflake(realTime);
        var withoutExplicit = new CachedThreadMeta { ThreadId = snowflake, CreatedAt = default };
        Assert.True(Math.Abs((withoutExplicit.GetEffectiveCreatedAt() - realTime).TotalSeconds) < 1);

        var fakeSmallId = new CachedThreadMeta { ThreadId = 5001, CreatedAt = default };
        Assert.Equal(DateTimeOffset.MinValue, fakeSmallId.GetEffectiveCreatedAt());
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
            var meta = MakeMeta(threadId: 300, ownerId: 0, createdAt: now.AddDays(-5));

            RecordAndEvaluate(harness, meta, thresholds, 301, 10, "超过保留期的老消息", now.AddHours(-26));
            for (var i = 1; i <= 10; i++)
            {
                RecordAndEvaluate(harness, meta, thresholds, (ulong)(310 + i), 10, $"消息序号{i}正文内容", now.AddMinutes(-20 + i));
            }

            RecordAndEvaluate(harness, meta, thresholds, 315, 10, "重复覆盖尝试", now.AddMinutes(-15));
            Assert.Equal(11, harness.Cache.GetThreadMessages(GuildId, 300).Count);
            Assert.Equal("消息序号5正文内容", harness.Cache.GetMessage(GuildId, 315)!.Content);

            var slice = harness.Cache.GetThreadContextAround(GuildId, 300, aroundMessageId: 315, limit: 4);
            Assert.Equal(4, slice.Count);
            Assert.Contains(slice, m => m.MessageId == 315);

            harness.Cache.UpdateThreadOwner(GuildId, 300, 9999);
            Assert.Equal(9999UL, harness.Cache.GetThreadMeta(GuildId, 300)!.OwnerId);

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
    public async Task NonOpSingleThreadFreq_EnforcesHourAndDayLimits_AppliesToNewAndOld_MergesBursts_AndExemptsReplies()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero);
            var newMeta = MakeMeta(threadId: 500, ownerId: 999, createdAt: t0.AddDays(-10));

            // 首楼不触发
            Assert.Null(RecordAndEvaluate(harness, newMeta, thresholds, 500, 10, "顶", t0));

            // 1. 2 分钟 burst 内连发 4 条低信息量消息只计 1 次，不误报；删除后仍计入
            Assert.Null(RecordAndEvaluate(harness, newMeta, thresholds, 501, 10, "dd", t0));
            Assert.Null(RecordAndEvaluate(harness, newMeta, thresholds, 502, 10, "<:a:1>", t0.AddSeconds(30)));
            Assert.Null(RecordAndEvaluate(harness, newMeta, thresholds, 503, 10, "捞", t0.AddSeconds(60)));
            Assert.Null(RecordAndEvaluate(harness, newMeta, thresholds, 504, 10, "👍", t0.AddSeconds(90)));
            harness.Cache.MarkDeleted(GuildId, 501, t0.AddMinutes(2), DeleteActorKind.Self);

            // 2. 紧邻他人发言 ≤ 10 分钟与 Reply 他人消息均豁免，不计入次数
            Assert.Null(RecordAndEvaluate(harness, newMeta, thresholds, 505, 20, "谢谢分享", t0.AddMinutes(15)));
            Assert.Null(RecordAndEvaluate(harness, newMeta, thresholds, 506, 10, "顶", t0.AddMinutes(20)));
            var replyMsg = MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 507,
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ThreadId = 500,
                AuthorId = 10,
                AuthorDisplayName = "User-10",
                CreatedAt = t0.AddMinutes(28),
                Content = "顶",
                ReferencedMessageId = 505,
                ReferencedAuthorId = 20,
            });
            Assert.Null(harness.Engine.EvaluateOnMessage(harness.Cache.RecordMessage(replyMsg, newMeta, thresholds), newMeta, thresholds));

            // 3. 超过他人回复豁免窗口后，第 2 次 burst 仍允许，第 3 次（含已删 burst #1）触发 1h 超频
            Assert.Null(RecordAndEvaluate(harness, newMeta, thresholds, 508, 10, "捞", t0.AddMinutes(35)));
            var hourTrigger = RecordAndEvaluate(harness, newMeta, thresholds, 509, 10, "👍", t0.AddMinutes(50));
            Assert.NotNull(hourTrigger);
            Assert.False(hourTrigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.NonOpSingleThreadFreq, hourTrigger.MatchedRules);
            Assert.Contains("1 小时", hourTrigger.Summary);
            Assert.Equal([501UL, 508UL, 509UL], hourTrigger.EvidenceMessageIds);

            // 4. 超过 30 天老帖同样适用 1h ≤ 2 次规则
            var oldMeta = MakeMeta(threadId: 520, ownerId: 999, createdAt: t0.AddDays(-60));
            Assert.Null(RecordAndEvaluate(harness, oldMeta, thresholds, 521, 11, "顶", t0));
            Assert.Null(RecordAndEvaluate(harness, oldMeta, thresholds, 522, 11, "dd", t0.AddMinutes(20)));
            var oldHourTrigger = RecordAndEvaluate(harness, oldMeta, thresholds, 523, 11, "up", t0.AddMinutes(45));
            Assert.NotNull(oldHourTrigger);
            Assert.False(oldHourTrigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.NonOpSingleThreadFreq, oldHourTrigger.MatchedRules);
            Assert.Contains("1 小时", oldHourTrigger.Summary);

            // 5. 24h 单日上限：加自然抖动避开等距脚本规则（不超 1h=2），第 12 次允许，第 13 次触发
            var dayMeta = MakeMeta(threadId: 530, ownerId: 999, createdAt: t0.AddDays(-45));
            var dayCursor = t0;
            int[] jitterMinutes = [95, 108, 121, 99, 114, 103, 126, 97, 111, 120, 104, 115];
            for (var i = 0; i < 12; i++)
            {
                Assert.Null(RecordAndEvaluate(harness, dayMeta, thresholds, (ulong)(540 + i), 12, "up", dayCursor));
                dayCursor = dayCursor.AddMinutes(jitterMinutes[i]);
            }

            var dayTrigger = RecordAndEvaluate(harness, dayMeta, thresholds, 552, 12, "up", dayCursor);
            Assert.NotNull(dayTrigger);
            Assert.False(dayTrigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.NonOpSingleThreadFreq, dayTrigger.MatchedRules);
            Assert.Contains("24 小时", dayTrigger.Summary);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task NonOpCrossThreadSweep_Allows15Threads_AndTriggersOn16thIn10Min()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;

            // 15 分钟前滑出窗口
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(600, 900, t0.AddDays(-5)), thresholds, 700, 10, "顶", t0.AddMinutes(-15)));
            // 自己当 OP 的帖不计入非 OP 扫版
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(699, 10, t0.AddDays(-5)), thresholds, 799, 10, "顶", t0));

            for (var i = 1; i <= 15; i++)
            {
                Assert.Null(RecordAndEvaluate(
                    harness,
                    MakeMeta((ulong)(600 + i), (ulong)(900 + i), t0.AddDays(-5)),
                    thresholds,
                    (ulong)(700 + i),
                    10,
                    "😋",
                    t0.AddSeconds(i * 15)));
            }

            // 同贴重复发不增加去重帖数
            Assert.Null(RecordAndEvaluate(
                harness, MakeMeta(615, 915, t0.AddDays(-5)), thresholds, 790, 10, "顶", t0.AddSeconds(240)));

            // 第 16 帖触发
            var trigger = RecordAndEvaluate(
                harness, MakeMeta(616, 916, t0.AddDays(-5)), thresholds, 716, 10, "顶", t0.AddSeconds(250));
            Assert.NotNull(trigger);
            Assert.False(trigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.NonOpCrossThreadSweep, trigger.MatchedRules);
            Assert.Equal(16, trigger.InvolvedThreadIds.Count);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OpNewThreadFreq_EnforcesHourAndDayBottomLine_AndExcludesFromOldMultiThreadRhythm()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
            var newMeta1 = MakeMeta(801, ownerId: 42, createdAt: t0.AddDays(-5), categoryId: 30001);

            // 1. 同新帖 1h 内 2 次允许，第 3 次触发
            Assert.Null(RecordAndEvaluate(harness, newMeta1, thresholds, 8101, 42, "up", t0));
            Assert.Null(RecordAndEvaluate(harness, newMeta1, thresholds, 8102, 42, "up", t0.AddMinutes(30)));
            var hourTrigger = RecordAndEvaluate(harness, newMeta1, thresholds, 8103, 42, "up", t0.AddMinutes(50));
            Assert.NotNull(hourTrigger);
            Assert.True(hourTrigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.OpNewThreadFreq, hourTrigger.MatchedRules);
            Assert.Contains("1 小时", hourTrigger.Summary);

            // 2. 新帖单日上限：加入自然人工抖动避免命中等距脚本规则（不超 1h=2），第 12 次允许，第 13 次触发
            var newMeta2 = MakeMeta(802, ownerId: 43, createdAt: t0.AddDays(-10), categoryId: 30001);
            var dayCursor = t0;
            int[] jitterMinutes = [95, 108, 121, 99, 114, 103, 126, 97, 111, 120, 104, 115];
            for (var i = 0; i < 12; i++)
            {
                Assert.Null(RecordAndEvaluate(harness, newMeta2, thresholds, (ulong)(8200 + i), 43, "up", dayCursor));
                dayCursor = dayCursor.AddMinutes(jitterMinutes[i]);
            }

            var dayTrigger = RecordAndEvaluate(harness, newMeta2, thresholds, 8212, 43, "up", dayCursor);
            Assert.NotNull(dayTrigger);
            Assert.Contains(ModerationRuleKind.OpNewThreadFreq, dayTrigger.MatchedRules);
            Assert.Contains("24 小时", dayTrigger.Summary);

            // 3. 多篇 30 天内新帖同时各顶 1 次（共 8 篇，超 A 窗 5 次）不应触发老帖多作品 A/B 规则
            for (var i = 1; i <= 8; i++)
            {
                var meta = MakeMeta((ulong)(8300 + i), ownerId: 44, createdAt: t0.AddDays(-15), categoryId: 30001);
                Assert.Null(RecordAndEvaluate(harness, meta, thresholds, (ulong)(8400 + i), 44, "捞", t0.AddSeconds(i * 10)));
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OpOldThreadCooldown_ImmediateBelow60m_SoftTwiceIn24h_AndAllows110m()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

            // 1. 间隔 < 60m 单次立即触发；同 2m burst 拆分发言不重复触发
            var old1 = MakeMeta(901, ownerId: 50, createdAt: t0.AddDays(-40));
            Assert.Null(RecordAndEvaluate(harness, old1, thresholds, 9101, 50, "顶", t0));
            Assert.Null(RecordAndEvaluate(harness, old1, thresholds, 9102, 50, "顶", t0.AddSeconds(30)));
            var imm = RecordAndEvaluate(harness, old1, thresholds, 9103, 50, "顶", t0.AddMinutes(45));
            Assert.NotNull(imm);
            Assert.Contains(ModerationRuleKind.OpOldThreadCooldown, imm.MatchedRules);
            Assert.Contains("立即触发线", imm.Summary);

            // 1b. < 10 分钟间隔应精确显示分与秒（如 2 分 9 秒）
            var oldEdge = MakeMeta(904, ownerId: 53, createdAt: t0.AddDays(-41));
            Assert.Null(RecordAndEvaluate(harness, oldEdge, thresholds, 9110, 53, "顶", t0));
            var edgeTrigger = RecordAndEvaluate(harness, oldEdge, thresholds, 9111, 53, "顶", t0.AddSeconds(129));
            Assert.NotNull(edgeTrigger);
            Assert.Contains("2 分 9 秒", edgeTrigger.Summary);

            // 2. 60~110m 轻度踩线：第 1 次放行，24h 内第 2 次触发
            var old2 = MakeMeta(902, ownerId: 51, createdAt: t0.AddDays(-45));
            Assert.Null(RecordAndEvaluate(harness, old2, thresholds, 9201, 51, "顶", t0));
            Assert.Null(RecordAndEvaluate(harness, old2, thresholds, 9202, 51, "顶", t0.AddMinutes(90)));
            var soft = RecordAndEvaluate(harness, old2, thresholds, 9203, 51, "顶", t0.AddMinutes(180));
            Assert.NotNull(soft);
            Assert.Contains(ModerationRuleKind.OpOldThreadCooldown, soft.MatchedRules);
            Assert.Contains("累计 2 次", soft.Summary);

            // 3. ≥ 110m（2h 减 10m 容差）且非等距脚本节律，连续多次均合法放行
            var old3 = MakeMeta(903, ownerId: 52, createdAt: t0.AddDays(-60));
            var oldCursor = t0;
            int[] oldGaps = [115, 129, 112, 138, 121];
            for (var i = 0; i < 6; i++)
            {
                Assert.Null(RecordAndEvaluate(harness, old3, thresholds, (ulong)(9300 + i), 52, "顶", oldCursor));
                if (i < oldGaps.Length)
                {
                    oldCursor = oldCursor.AddMinutes(oldGaps[i]);
                }
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OpOldMultiThreadRhythm_DualRollingWindow_AllowsPureA_PureB_Scattered_BlocksOverlayAndOver15_CategoryIsolated()
    {
        var dir = CreateTempDir();
        try
        {
            await using var harness = CreateCacheHarness(dir);
            var thresholds = new RuleThresholds();
            var t0 = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
            const ulong catA = 30001;
            const ulong catB = 30002;

            // 1. 纯节奏 A：每 2 小时顶 5 篇老帖 -> 任意 110m 窗 ≤ 5，放行
            for (var wave = 0; wave < 3; wave++)
            {
                for (var i = 0; i < 5; i++)
                {
                    var tid = (ulong)(1000 + wave * 10 + i);
                    Assert.Null(RecordAndEvaluate(
                        harness, MakeMeta(tid, 61, t0.AddDays(-50), catA), thresholds,
                        tid * 10 + 1, 61, "顶", t0.AddMinutes(wave * 120 + i)));
                }
            }

            // 2. 纯节奏 B：一次顶 10 贴，隔 6h15m 再顶 5 贴 -> 任意 345m 窗 ≤ 15，放行
            for (var i = 0; i < 10; i++)
            {
                var tid = (ulong)(1100 + i);
                Assert.Null(RecordAndEvaluate(
                    harness, MakeMeta(tid, 62, t0.AddDays(-50), catA), thresholds,
                    tid * 10 + 1, 62, "顶", t0.AddMinutes(i)));
            }

            for (var i = 0; i < 5; i++)
            {
                var tid = (ulong)(1120 + i);
                Assert.Null(RecordAndEvaluate(
                    harness, MakeMeta(tid, 62, t0.AddDays(-50), catA), thresholds,
                    tid * 10 + 1, 62, "顶", t0.AddMinutes(375 + i)));
            }

            // 3. 散装 1+1：10:00 顶 1 篇，11:15 顶另一篇 -> 110m 窗仅 2 ≤ 5，放行不误杀
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(1201, 63, t0.AddDays(-50), catA), thresholds, 12011, 63, "顶", t0));
            Assert.Null(RecordAndEvaluate(harness, MakeMeta(1202, 63, t0.AddDays(-50), catA), thresholds, 12021, 63, "顶", t0.AddMinutes(75)));

            // 4. A + B 叠加（10:00 顶 5 贴、12:00 顶 5 贴、14:00 顶 12 贴）-> 第 16 贴双窗齐爆拦截
            for (var i = 0; i < 5; i++)
            {
                var tid = (ulong)(1300 + i);
                Assert.Null(RecordAndEvaluate(harness, MakeMeta(tid, 64, t0.AddDays(-50), catA), thresholds, tid * 10, 64, "顶", t0.AddMinutes(i)));
            }

            for (var i = 0; i < 5; i++)
            {
                var tid = (ulong)(1310 + i);
                Assert.Null(RecordAndEvaluate(harness, MakeMeta(tid, 64, t0.AddDays(-50), catA), thresholds, tid * 10, 64, "顶", t0.AddMinutes(120 + i)));
            }

            DetectionTrigger? overlayTrigger = null;
            for (var i = 0; i < 6; i++)
            {
                var tid = (ulong)(1320 + i);
                overlayTrigger = RecordAndEvaluate(harness, MakeMeta(tid, 64, t0.AddDays(-50), catA), thresholds, tid * 10, 64, "顶", t0.AddMinutes(240 + i));
            }

            Assert.NotNull(overlayTrigger);
            Assert.Contains(ModerationRuleKind.OpOldMultiThreadRhythm, overlayTrigger.MatchedRules);

            // 5. 不同 Category（各自对应独立 ForumChannel）独立统计：catA 顶 12 篇 + catB 顶 5 篇 -> 各自分区内均合法
            for (var i = 0; i < 12; i++)
            {
                var tid = (ulong)(1400 + i);
                Assert.Null(RecordAndEvaluate(harness, MakeMeta(tid, 65, t0.AddDays(-50), catA, forumChannelId: 40001), thresholds, tid * 10, 65, "顶", t0.AddMinutes(i)));
            }

            for (var i = 0; i < 5; i++)
            {
                var tid = (ulong)(1450 + i);
                Assert.Null(RecordAndEvaluate(harness, MakeMeta(tid, 65, t0.AddDays(-50), catB, forumChannelId: 40002), thresholds, tid * 10, 65, "顶", t0.AddMinutes(20 + i)));
            }

            // 6. 单波 16 贴超 B 上限拦截
            DetectionTrigger? burst16 = null;
            for (var i = 0; i < 16; i++)
            {
                var tid = (ulong)(1500 + i);
                burst16 = RecordAndEvaluate(harness, MakeMeta(tid, 66, t0.AddDays(-50), catA), thresholds, tid * 10, 66, "顶", t0.AddMinutes(i));
            }

            Assert.NotNull(burst16);
            Assert.Contains(ModerationRuleKind.OpOldMultiThreadRhythm, burst16.MatchedRules);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ScriptPatternDetector_CatchesPeriodicWithLeadingNoise_SelfFixedDeletes_AndFixedOrderCycle()
    {
        var dir = CreateTempDir();
        try
        {
            var auditor = new StubDeleteAuditor();
            await using var harness = CreateCacheHarness(dir, auditor);
            var thresholds = new RuleThresholds();
            var t0 = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

            // 1. 前缀带 1 条手动干扰消息，随后卡老帖冷却每 125 分钟精准定时顶 5 次 -> 滑窗子段应捕获 ScriptPatternSuspected
            var oldMeta = MakeMeta(1601, ownerId: 71, createdAt: t0.AddDays(-60));
            Assert.Null(RecordAndEvaluate(harness, oldMeta, thresholds, 16000, 71, "手顶一下", t0));
            DetectionTrigger? periodicTrigger = null;
            var scriptStart = t0.AddMinutes(137);
            for (var i = 0; i < 5; i++)
            {
                periodicTrigger = RecordAndEvaluate(
                    harness,
                    oldMeta,
                    thresholds,
                    (ulong)(16001 + i),
                    71,
                    "up",
                    scriptStart.AddSeconds(i * 7500));
            }

            Assert.NotNull(periodicTrigger);
            Assert.Contains(ModerationRuleKind.ScriptPatternSuspected, periodicTrigger.MatchedRules);
            Assert.Contains("疑似定时脚本", periodicTrigger.Summary);

            // 2. 路线 B：普通删旧顶帖（存活 300s）不调 Audit Log；≤10s 短删仍补查 Audit Log 留证，但永不单独立案
            var deleteMeta = MakeMeta(1602, ownerId: 72, createdAt: t0.AddDays(-5));
            RecordAndEvaluate(harness, deleteMeta, thresholds, 16100, 72, "整理旧顶帖", t0);
            Assert.Null(await harness.DeleteTracker.HandleMessageDeletedAsync(GuildId, 16100, t0.AddSeconds(300), thresholds, CancellationToken.None));
            Assert.Equal(0, auditor.CallCount);

            auditor.NextResult = DeleteActorKind.Self;
            for (var i = 0; i < 6; i++)
            {
                var at = t0.AddMinutes(10 + i * 30);
                var msgId = (ulong)(16200 + i);
                RecordAndEvaluate(harness, deleteMeta, thresholds, msgId, 72, ".", at);
                Assert.Null(await harness.DeleteTracker.HandleMessageDeletedAsync(
                    GuildId, msgId, at.AddMilliseconds(3100), thresholds, CancellationToken.None));
                Assert.Equal(DeleteActorKind.Self, harness.Cache.GetMessage(GuildId, msgId)?.DeleteActorKind);
            }

            Assert.Equal(6, auditor.CallCount);

            // Moderator 删除 5 次不触发
            auditor.NextResult = DeleteActorKind.Moderator;
            for (var i = 0; i < 5; i++)
            {
                var at = t0.AddMinutes(10 + i * 30);
                var msgId = (ulong)(16300 + i);
                RecordAndEvaluate(harness, deleteMeta, thresholds, msgId, 73, ".", at);
                Assert.Null(await harness.DeleteTracker.HandleMessageDeletedAsync(
                    GuildId, msgId, at.AddSeconds(5), thresholds, CancellationToken.None));
            }

            // 3. 固定顺序 3 帖规律循环 3 轮触发 ScriptPatternSuspected
            var cycleMetas = new[]
            {
                MakeMeta(1651, ownerId: 74, createdAt: t0.AddDays(-5)),
                MakeMeta(1652, ownerId: 74, createdAt: t0.AddDays(-5)),
                MakeMeta(1653, ownerId: 74, createdAt: t0.AddDays(-5)),
            };
            DetectionTrigger? cycleTrigger = null;
            ulong seq = 16500;
            for (var round = 0; round < 3; round++)
            {
                for (var idx = 0; idx < 3; idx++)
                {
                    cycleTrigger = RecordAndEvaluate(
                        harness,
                        cycleMetas[idx],
                        thresholds,
                        seq++,
                        74,
                        "up",
                        t0.AddMinutes(round * 120).AddSeconds(idx * 10));
                }
            }

            Assert.NotNull(cycleTrigger);
            Assert.Contains(ModerationRuleKind.ScriptPatternSuspected, cycleTrigger.MatchedRules);
            Assert.Contains("轮巡脚本", cycleTrigger.Summary);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void ScriptPatternDetector_MillisecondDeleteBacktest_AndTightenedCycleRules()
    {
        var t0 = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

        static List<CachedForumMessage> BuildDeleted(ulong userId, DateTimeOffset start, int[] lifeMs, DeleteActorKind actor)
        {
            var list = new List<CachedForumMessage>(lifeMs.Length);
            for (var i = 0; i < lifeMs.Length; i++)
            {
                var at = start.AddMinutes(i * 15);
                var msg = MessageAnalyzer.Analyze(new RawMessageInput
                {
                    MessageId = userId * 1000 + (ulong)i,
                    GuildId = GuildId,
                    ForumChannelId = ForumId,
                    ThreadId = 9901,
                    AuthorId = userId,
                    AuthorDisplayName = $"U{userId}",
                    CreatedAt = at,
                    Content = "dd",
                });
                msg.DeletedAt = at.AddMilliseconds(lifeMs[i]);
                msg.DeleteActorKind = actor;
                list.Add(msg);
            }

            return list;
        }

        // 1) 线上真实误报回测：mod-00004 / mod-00005 人类手速抖动均不得命中
        var case4Msgs = BuildDeleted(1, t0, [5236, 3050, 3590, 3140, 3037, 3790], DeleteActorKind.Self);
        var case5Msgs = BuildDeleted(2, t0, [3100, 3550, 2880, 2810, 2514], DeleteActorKind.Self);
        Assert.Empty(ScriptPatternDetector.ComputeFixedDelayDeleteMatches(case4Msgs));
        Assert.Empty(ScriptPatternDetector.ComputeFixedDelayDeleteMatches(case5Msgs));

        // 2) 超人类极速秒删：5 次 <= 800ms 命中 High + IsUltraFast
        var ultraFastMsgs = BuildDeleted(3, t0, [350, 420, 510, 620, 740], DeleteActorKind.Self);
        var ultraMatch = Assert.Single(ScriptPatternDetector.ComputeFixedDelayDeleteMatches(ultraFastMsgs));
        Assert.Equal("FixedDelaySelfDelete", ultraMatch.Kind);
        Assert.Equal("High", ultraMatch.Strength);
        Assert.True(ultraMatch.IsUltraFast);
        Assert.Equal(5, ultraMatch.InBandCount);

        // 3) 固定毫秒延时机械脚本：6 次集中 170ms 内 (sd≈56.8ms) 命中 High 且非 IsUltraFast
        var tightScriptMsgs = BuildDeleted(4, t0, [3080, 3120, 3150, 3190, 3210, 3250], DeleteActorKind.Self);
        var tightMatch = Assert.Single(ScriptPatternDetector.ComputeFixedDelayDeleteMatches(tightScriptMsgs));
        Assert.Equal("FixedDelaySelfDelete", tightMatch.Kind);
        Assert.Equal("High", tightMatch.Strength);
        Assert.False(tightMatch.IsUltraFast);
        Assert.Equal(170, tightMatch.SpreadMs);
        Assert.True(tightMatch.StdevMs <= ScriptPatternDetector.FixedDelayHighMaxStdevMs);

        // 4) FixedOrderCycle 收紧验证
        static List<CachedForumMessage> BuildCycle(ulong userId, DateTimeOffset start, ulong[] threadIds, int[] roundOffsetsSeconds)
        {
            var list = new List<CachedForumMessage>();
            ulong seq = userId * 10000;
            foreach (var offset in roundOffsetsSeconds)
            {
                for (var i = 0; i < threadIds.Length; i++)
                {
                    list.Add(MessageAnalyzer.Analyze(new RawMessageInput
                    {
                        MessageId = seq++,
                        GuildId = GuildId,
                        ForumChannelId = ForumId,
                        ThreadId = threadIds[i],
                        AuthorId = userId,
                        AuthorDisplayName = $"U{userId}",
                        CreatedAt = start.AddSeconds(offset + i * 10),
                        Content = "up",
                    }));
                }
            }

            return list;
        }

        // 2 帖 4 轮不再命中
        var twoThreads4 = BuildCycle(10, t0, [101, 102], [0, 7200, 14400, 21600]);
        Assert.Empty(ScriptPatternDetector.ComputeFixedOrderCycleMatches(twoThreads4));

        // 2 帖 5 轮每 2 小时误差 ±5 分钟（极差 600s > 60s）仅 Medium
        var twoThreads5Jitter = BuildCycle(11, t0, [101, 102], [0, 6900, 14400, 21300, 28800]);
        var jitterMatch = Assert.Single(ScriptPatternDetector.ComputeFixedOrderCycleMatches(twoThreads5Jitter));
        Assert.Equal("Medium", jitterMatch.Strength);
        Assert.False(jitterMatch.RegularTiming);

        // 3 帖 3 轮精准间隔命中 High
        var threeThreads3Exact = BuildCycle(12, t0, [201, 202, 203], [0, 7200, 14400]);
        var exactMatch = Assert.Single(ScriptPatternDetector.ComputeFixedOrderCycleMatches(threeThreads3Exact));
        Assert.Equal("High", exactMatch.Strength);
        Assert.True(exactMatch.RegularTiming);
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
            var meta = MakeMeta(821, ownerId: 42, createdAt: t0.AddDays(-5));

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
    public async Task ExemptAuthor_RecordedInCacheForConversationAndAiContext_NeverTriggersRules()
    {
        var dir = CreateTempDir();
        try
        {
            var auditor = new StubDeleteAuditor();
            await using var harness = CreateCacheHarness(dir, auditor);
            var thresholds = new RuleThresholds();
            var t0 = DateTimeOffset.UtcNow;
            var meta = MakeMeta(threadId: 950, ownerId: 55, createdAt: t0.AddDays(-5));
            var staffOpMeta = MakeMeta(threadId: 951, ownerId: 88, createdAt: t0.AddDays(-5));

            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9501, 10, "顶", t0));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9502, 10, "顶", t0.AddMinutes(5)));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9503, 88, "请勿刷屏", t0.AddMinutes(10), isExemptAuthor: true));
            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9504, 10, "顶", t0.AddMinutes(15)));
            // 9503（管理/豁免发言）已写入缓存，因此紧邻其后 5m 的 9504 获对话豁免（返回 null）；
            // 但 9505 紧邻用户本人而非他人，计为 1h 内第 3 次 burst 并触发单帖超频。
            var thirdBurstTrigger = RecordAndEvaluate(harness, meta, thresholds, 9505, 10, "顶", t0.AddMinutes(20));
            Assert.NotNull(thirdBurstTrigger);
            Assert.Contains(ModerationRuleKind.NonOpSingleThreadFreq, thirdBurstTrigger.MatchedRules);

            Assert.Null(RecordAndEvaluate(harness, meta, thresholds, 9506, 88, "这个排版建议调整一下", t0.AddMinutes(25), isExemptAuthor: true));
            Assert.Null(RecordAndEvaluate(harness, staffOpMeta, thresholds, 9511, 88, "顶", t0, isExemptAuthor: true));
            Assert.Null(RecordAndEvaluate(harness, staffOpMeta, thresholds, 9512, 88, "顶", t0.AddMinutes(5), isExemptAuthor: true));
            Assert.Null(await harness.DeleteTracker.HandleMessageDeletedAsync(GuildId, 9511, t0.AddSeconds(5), thresholds, CancellationToken.None));

            Assert.Equal(0, auditor.CallCount);
            Assert.NotNull(harness.Cache.GetMessage(GuildId, 9511)!.DeletedAt);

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
            Assert.False(loader.Value.GuildConfigs.Values.First().AutoNotify);
            Assert.Equal(16, loader.Value.GuildConfigs.Values.First().Thresholds.CrossThreadMinThreads);
        }
        finally
        {
            if (logger is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }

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
            ForumChannelId = meta.ForumChannelId,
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
        DateTimeOffset? createdAt = null,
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
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow.AddDays(-5),
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task ForumMessageCache_CorruptFileOnStartup_ArchivesRebuildsAndReportsThenResolvesIncident()
    {
        var dir = CreateTempDir();
        var logger = new LoggerBuilder().SetLoggerName($"ModCorrupt-{Guid.NewGuid():N}").Build();
        var reporter = new RecordingHealthReporter();
        try
        {
            var corruptPath = Path.Combine(dir, ForumMessageCache.DefaultFileName);
            await File.WriteAllTextAsync(corruptPath, "{ not-valid-json");

            await using (var cache = new ForumMessageCache(
                logger,
                dir,
                ForumMessageCache.DefaultFileName,
                TimeSpan.FromMinutes(3),
                pruneOnLoad: true,
                reporter))
            {
                var archived = Directory.GetFiles(dir, $"{ForumMessageCache.DefaultFileName}.corrupt-*");
                Assert.Single(archived);
                Assert.Contains(reporter.Events, e =>
                    e is { Category: "Storage", Severity: IncidentSeverity.Warning, DedupeKey: "message-cache-store", Resolved: false });

                var now = DateTimeOffset.UtcNow;
                cache.RecordMessage(
                    MessageAnalyzer.Analyze(new RawMessageInput
                    {
                        MessageId = 99001,
                        GuildId = GuildId,
                        ForumChannelId = ForumId,
                        ThreadId = 88001,
                        AuthorId = 42,
                        AuthorDisplayName = "Tester",
                        CreatedAt = now,
                        Content = "重建后的有效消息内容",
                    }, minSubstantiveChars: 5),
                    MakeMeta(88001, 42, now),
                    new RuleThresholds());

                await cache.SaveAndFlushAsync(force: true);

                Assert.Contains(reporter.Events, e =>
                    e is { Category: "Storage", DedupeKey: "message-cache-store", Resolved: true });
            }

            await using var reloaded = new ForumMessageCache(
                logger,
                dir,
                ForumMessageCache.DefaultFileName,
                TimeSpan.FromMinutes(3),
                pruneOnLoad: true,
                reporter);
            var msg = reloaded.GetMessage(GuildId, 99001);
            Assert.NotNull(msg);
            Assert.Equal("重建后的有效消息内容", msg.Content);
        }
        finally
        {
            if (logger is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }

            TryDeleteDir(dir);
        }
    }

    private static CacheHarness CreateCacheHarness(string dir, IMessageDeleteAuditor? auditor = null)
    {
        var logger = new LoggerBuilder().SetLoggerName($"ModTest-{Guid.NewGuid():N}").Build();
        var cache = new ForumMessageCache(logger, dir);
        var engine = new RuleDetectionEngine(cache);
        var tracker = new MessageDeleteTracker(logger, cache, engine, auditor ?? new StubDeleteAuditor());
        return new CacheHarness(logger, cache, engine, tracker);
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

    private sealed class StubDeleteAuditor : IMessageDeleteAuditor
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

    private sealed record RecordedHealthEvent(
        string Category,
        IncidentSeverity? Severity,
        string DedupeKey,
        bool Resolved);

    private sealed class RecordingHealthReporter : IModerationHealthReporter
    {
        public List<RecordedHealthEvent> Events { get; } = [];

        public void RegisterScheduledJobs(Lunarium.Scheduler.LunariumScheduler scheduler, TimeSpan? defaultGracePeriod = null) { }

        public Task RunScheduledJobAsync(
            Lunarium.Scheduler.LunariumScheduler? scheduler,
            Func<Lunarium.Bot.Framework.Health.HealthJobContext, Task> action,
            Lunarium.Bot.Framework.Health.HealthJobOptions? options = null,
            string? fallbackJobId = null,
            CancellationToken cancellationToken = default) =>
            action(new Lunarium.Bot.Framework.Health.HealthJobContext(
                fallbackJobId ?? "test",
                execId: string.Empty,
                startedAt: DateTimeOffset.UtcNow,
                isImportant: options?.ImportantOnFailure ?? false,
                nextExpectedStartAt: options?.NextExpectedStartAt,
                hasExplicitNextExpectedStart: options?.NextExpectedStartAt is not null));

        public void ReportIncident(string category, IncidentSeverity severity, string title, string? detail = null, string? dedupeKey = null) =>
            Events.Add(new RecordedHealthEvent(category, severity, dedupeKey ?? string.Empty, Resolved: false));

        public void ResolveIncidentIfActive(string category, string dedupeKey, string title, string? detail = null) =>
            Events.Add(new RecordedHealthEvent(category, null, dedupeKey, Resolved: true));
    }

    private sealed class CacheHarness(
        ILogger logger,
        ForumMessageCache cache,
        RuleDetectionEngine engine,
        MessageDeleteTracker deleteTracker) : IAsyncDisposable
    {
        public ForumMessageCache Cache { get; } = cache;
        public RuleDetectionEngine Engine { get; } = engine;
        public MessageDeleteTracker DeleteTracker { get; } = deleteTracker;

        public async ValueTask DisposeAsync()
        {
            await Cache.DisposeAsync();
            if (logger is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }
}
