using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Discord;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Bot.Proto.Archive;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class TriageLedgerAndEnforcementTests
{
    private const ulong GuildId = 10001;
    private const ulong ForumId = 20001;

    [Fact]
    public async Task ViolationLedger_7DaySlidingChainBreak_SoftRevokeErrors_ManualReset_AndPersistence()
    {
        var dir = CreateTempDir();
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
            var logger = CreateLogger();

            int rec2Id;
            await using (var store = CreateLedgerStore(logger, dir))
            await using (var ledger = new ViolationLedgerService(logger, store))
            {
                await ledger.RecordViolationAsync(GuildId, 50, 1, 1, ModerationRuleKind.NonOpCrossThreadSweep, false, "r1", 999, null, null, t0);
                var r2 = await ledger.RecordViolationAsync(GuildId, 50, 2, 2, ModerationRuleKind.NonOpCrossThreadSweep, false, "r2", 999, 60, null, t0.AddDays(3));
                rec2Id = r2.RecordId;

                var statusDay6 = ledger.GetUserStatus(GuildId, 50, cleanResetDays: 7, t0.AddDays(6));
                Assert.Equal(2, statusDay6.ActiveStreakCount);
                Assert.Equal(3, statusDay6.RecommendedTier);

                // 跨 7 天断链：第 15 天新违规，前两条自动清零，仅第 15 天算 1 次
                await ledger.RecordViolationAsync(GuildId, 50, 3, 1, ModerationRuleKind.NonOpSameThreadRepeat, false, "r3", 999, null, null, t0.AddDays(15));
                var statusDay16 = ledger.GetUserStatus(GuildId, 50, cleanResetDays: 7, t0.AddDays(16));
                Assert.Equal(1, statusDay16.ActiveStreakCount);
                Assert.Equal(2, statusDay16.RecommendedTier);

                // 距最后一次处罚超过 7 天 -> 自动清零
                var statusDay25 = ledger.GetUserStatus(GuildId, 50, cleanResetDays: 7, t0.AddDays(25));
                Assert.Equal(0, statusDay25.ActiveStreakCount);
                Assert.Equal(1, statusDay25.RecommendedTier);

                // 软撤销 + 重复撤销报错 + 不存在记录报错
                var (revoked, _, _) = await ledger.RevokeRecordAsync(GuildId, rec2Id, 888, "误判", t0.AddDays(4));
                Assert.True(revoked);

                var (revokedAgain, errAgain, _) = await ledger.RevokeRecordAsync(GuildId, rec2Id, 888, "重复", t0.AddDays(4));
                Assert.False(revokedAgain);
                Assert.Contains("已经被撤销", errAgain);

                var (missingOk, errMissing, _) = await ledger.RevokeRecordAsync(GuildId, 99999, 888, "不存在", t0.AddDays(4));
                Assert.False(missingOk);
                Assert.Contains("未找到", errMissing);

                // 手工清零 -> 活跃计数归 0 但历史 3 条仍保留
                await ledger.ResetUserStreakAsync(GuildId, 50, 888, "申诉通过", t0.AddDays(16));
                var statusAfterReset = ledger.GetUserStatus(GuildId, 50, cleanResetDays: 7, t0.AddDays(17));
                Assert.Equal(0, statusAfterReset.ActiveStreakCount);
                Assert.Equal(3, statusAfterReset.RecentRecords.Count);
            }

            // 模拟重启重载
            await using var store2 = CreateLedgerStore(logger, dir);
            await using var ledger2 = new ViolationLedgerService(logger, store2);
            var reloaded = ledger2.GetUserStatus(GuildId, 50, cleanResetDays: 7, t0.AddDays(17));
            Assert.Equal(0, reloaded.ActiveStreakCount);
            Assert.Equal(3, reloaded.RecentRecords.Count);
            Assert.NotNull(reloaded.LastManualReset);
            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ViolationLedger_AsOfQuery_IgnoresFutureRecordsRevocationsAndManualResets()
    {
        var dir = CreateTempDir();
        try
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
            var logger = CreateLogger();
            await using var store = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, store);

            var r1 = await ledger.RecordViolationAsync(GuildId, 60, 1, 1, ModerationRuleKind.NonOpCrossThreadSweep, false, "r1", 999, null, null, t0);
            var r2 = await ledger.RecordViolationAsync(GuildId, 60, 2, 2, ModerationRuleKind.NonOpCrossThreadSweep, false, "r2", 999, null, null, t0.AddDays(2));
            var r3 = await ledger.RecordViolationAsync(GuildId, 60, 3, 1, ModerationRuleKind.NonOpSameThreadRepeat, false, "r3", 999, null, null, t0.AddDays(20));
            await ledger.RevokeRecordAsync(GuildId, r2.RecordId, 888, "后来撤销", t0.AddDays(4));
            await ledger.ResetUserStreakAsync(GuildId, 60, 888, "后来清零", t0.AddDays(25));

            // 第 1 天：只能看到 r1；未来记录、未来撤销/清零全部不可见
            var s1 = ledger.GetUserStatus(GuildId, 60, cleanResetDays: 7, t0.AddDays(1));
            Assert.Equal(1, s1.ActiveStreakCount);
            Assert.Single(s1.RecentRecords);
            Assert.Equal(r1.RecordId, s1.RecentRecords[0].RecordId);
            Assert.Null(s1.LastManualReset);

            // 第 3 天：r1+r2 有效，r2 尚未被撤销，r3 仍不可见
            var s3 = ledger.GetUserStatus(GuildId, 60, cleanResetDays: 7, t0.AddDays(3));
            Assert.Equal(2, s3.ActiveStreakCount);
            Assert.Equal(2, s3.RecentRecords.Count);
            Assert.DoesNotContain(s3.RecentRecords, r => r.RecordId == r3.RecordId);
            Assert.All(s3.RecentRecords, r => Assert.False(r.IsRevoked));

            // 第 5 天：r2 的撤销已生效 -> 活跃计数回到 1，但近期记录仍可见且标记已撤销
            var s5 = ledger.GetUserStatus(GuildId, 60, cleanResetDays: 7, t0.AddDays(5));
            Assert.Equal(1, s5.ActiveStreakCount);
            Assert.Equal(2, s5.RecentRecords.Count);
            Assert.True(s5.RecentRecords.Single(r => r.RecordId == r2.RecordId).IsRevoked);

            // 第 21 天：r3 可见，r1 因跨 7 天断链被清掉；未来清零仍未生效
            var s21 = ledger.GetUserStatus(GuildId, 60, cleanResetDays: 7, t0.AddDays(21));
            Assert.Equal(1, s21.ActiveStreakCount);
            Assert.Equal(r3.RecordId, s21.ActiveRecords[0].RecordId);
            Assert.Equal(3, s21.RecentRecords.Count);
            Assert.Null(s21.LastManualReset);

            // 第 26 天：清零生效，活跃计数归 0，历史记录保留
            var s26 = ledger.GetUserStatus(GuildId, 60, cleanResetDays: 7, t0.AddDays(26));
            Assert.Equal(0, s26.ActiveStreakCount);
            Assert.Equal(3, s26.RecentRecords.Count);
            Assert.NotNull(s26.LastManualReset);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void PunishmentTierTable_CoversAll8Tiers_Clamping_Overrides_AndErrorPaths()
    {
        // 全 8 档默认值 + 越界钳位
        Assert.Equal(1, PunishmentTierTable.GetSpec(0).Tier);
        Assert.Null(PunishmentTierTable.GetSpec(1).TimeoutMinutes);
        Assert.Null(PunishmentTierTable.GetSpec(2).TimeoutMinutes);
        Assert.Null(PunishmentTierTable.GetSpec(3).TimeoutMinutes);
        Assert.Equal(ThreadEnforcementAction.None, PunishmentTierTable.GetSpec(3).OpThreadAction);
        Assert.False(PunishmentTierTable.GetSpec(3).ShouldPublicize);

        Assert.Equal(60, PunishmentTierTable.GetSpec(4).TimeoutMinutes);
        Assert.Equal(12 * 60, PunishmentTierTable.GetSpec(4).OpThreadDurationMinutes);
        Assert.True(PunishmentTierTable.GetSpec(4).ShouldPublicize);

        Assert.Equal(360, PunishmentTierTable.GetSpec(5).TimeoutMinutes);
        Assert.Equal(24 * 60, PunishmentTierTable.GetSpec(5).OpThreadDurationMinutes);

        Assert.Equal(720, PunishmentTierTable.GetSpec(6).TimeoutMinutes);
        Assert.Equal(48 * 60, PunishmentTierTable.GetSpec(6).OpThreadDurationMinutes);

        Assert.Equal(1080, PunishmentTierTable.GetSpec(7).TimeoutMinutes);
        Assert.Equal(ThreadEnforcementAction.ThreadLock, PunishmentTierTable.GetSpec(7).OpThreadAction);
        Assert.Equal(24 * 60, PunishmentTierTable.GetSpec(7).OpThreadDurationMinutes);

        Assert.Equal(8, PunishmentTierTable.GetSpec(99).Tier);
        Assert.Equal(1440, PunishmentTierTable.GetSpec(8).TimeoutMinutes);
        Assert.True(PunishmentTierTable.GetSpec(8).RequiresManualPermissionReview);
        Assert.Equal(72 * 60, PunishmentTierTable.GetSpec(8).OpThreadDurationMinutes);

        // disableTimeout 在提醒档（1~3）保持提醒，在处罚档（4~8）跳过且不误发提醒 DM
        var reminderPlan = PunishmentTierTable.ResolvePlan(2, applyOpThreadPenalty: true, disableTimeout: true);
        Assert.True(reminderPlan.IsReminderOnly);
        var highSkipPlan = PunishmentTierTable.ResolvePlan(4, applyOpThreadPenalty: true, disableTimeout: true);
        Assert.False(highSkipPlan.IsReminderOnly);
        Assert.Null(highSkipPlan.TimeoutMinutes);

        // 自定义覆盖：组合时长 1d12h、永久锁帖、不处理、禁用禁言
        Assert.True(PunishmentTierTable.TryParseCustomThreadOverride("优先归档 1d12h", out var a1, out var m1, out var p1, out _));
        Assert.Equal(ThreadEnforcementAction.PriorityArchive, a1);
        Assert.Equal(36 * 60, m1);
        Assert.False(p1);

        Assert.True(PunishmentTierTable.TryParseCustomThreadOverride("锁帖 永久", out var a2, out var m2, out var p2, out _));
        Assert.Equal(ThreadEnforcementAction.ThreadLock, a2);
        Assert.Null(m2);
        Assert.True(p2);

        Assert.True(PunishmentTierTable.TryParseCustomThreadOverride("不处理", out var a3, out _, out _, out _));
        Assert.Equal(ThreadEnforcementAction.None, a3);

        Assert.False(PunishmentTierTable.TryParseCustomThreadOverride("随便写 7d", out _, out _, out _, out var badActErr));
        Assert.Contains("格式无效", badActErr);

        Assert.True(PunishmentTierTable.TryParseCustomTimeoutOverride("0", out var toMins, out var disableTo, out _));
        Assert.Null(toMins);
        Assert.True(disableTo);

        // 超过 Discord 28 天禁言上限被拒绝
        Assert.False(PunishmentTierTable.TryParseCustomTimeoutOverride("30d", out _, out _, out var overErr));
        Assert.Contains("超出允许上限", overErr);

        // 多帖子解析去重 + 跨服链接拒绝
        Assert.True(PunishmentTierTable.TryParseThreadTargets(
            $"<#111>, 222 111 https://discord.com/channels/{GuildId}/333/444",
            GuildId,
            out var threads,
            out _));
        Assert.Equal([111UL, 222UL, 333UL], threads);

        Assert.False(PunishmentTierTable.TryParseThreadTargets(
            "https://discord.com/channels/99999/333",
            GuildId,
            out _,
            out var err));
        Assert.Contains("不属于当前服务器", err);
    }

    [Fact]
    public async Task TriageService_ExercisesAll4Tools_FiltersOtherOpThreadHallucination_DismissesHigh_AndHandlesDisabledOrUnavailable()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            var configLoader = CreateConfigLoader(logger, dir, enableAi: true);
            await using var msgStore = CreateMessageStore(logger, dir);
            await using var cache = new ForumMessageCache(logger, msgStore);
            await using var ledgerStore = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);

            var t0 = DateTimeOffset.UtcNow;
            var ownMeta = new CachedThreadMeta
            {
                ThreadId = 500,
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ForumName = "女性向",
                Title = "OP自己的帖",
                OwnerId = 42,
                CreatedAt = t0.AddHours(-2),
                UpdatedAt = t0,
            };
            var otherMeta = new CachedThreadMeta
            {
                ThreadId = 600,
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ForumName = "女性向",
                Title = "别人的帖",
                OwnerId = 999,
                CreatedAt = t0.AddHours(-2),
                UpdatedAt = t0,
            };

            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 501, GuildId = GuildId, ForumChannelId = ForumId, ThreadId = 500,
                AuthorId = 42, AuthorDisplayName = "Author42", CreatedAt = t0, Content = "up",
            }), ownMeta, new RuleThresholds());
            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 601, GuildId = GuildId, ForumChannelId = ForumId, ThreadId = 600,
                AuthorId = 42, AuthorDisplayName = "Author42", CreatedAt = t0, Content = "路过评论一下",
            }), otherMeta, new RuleThresholds());

            var trigger = new DetectionTrigger
            {
                GuildId = GuildId,
                UserId = 42,
                UserDisplayName = "Author42",
                IsOpViolation = true,
                MatchedRules = [ModerationRuleKind.OpHighFreqSelfBump],
                InvolvedThreadIds = [500],
                EvidenceMessageIds = [501],
                TriggerThreadId = 500,
                TriggerMessageId = 501,
                DetectedAt = t0,
                Summary = "OP 24h 自顶 5 次",
            };

            // 1. 调齐全部 4 个缓存工具 + 校验 OP 违规不能混入他人名下的真实缓存帖 600 + Low Dismiss 强制升级
            var allToolsRunner = new StubAgentRunner(async (req, ct) =>
            {
                var ctxTool = req.Tools.Single(t => t.Name == "get_thread_context");
                var ctxJson = await ctxTool.ExecuteAsync(JsonDocument.Parse("""{"thread_id":500,"around_message_id":501,"limit":10}""").RootElement, ct);
                Assert.Contains("女性向", ctxJson);
                Assert.Contains("OP/嫌疑人", ctxJson);

                var recentTool = req.Tools.Single(t => t.Name == "get_user_recent_messages");
                var recentJson = await recentTool.ExecuteAsync(JsonDocument.Parse("""{"user_id":42,"window_hours":24}""").RootElement, ct);
                Assert.Contains("\"DistinctThreads\":2", recentJson);

                var metaTool = req.Tools.Single(t => t.Name == "get_thread_meta");
                var metaJson = await metaTool.ExecuteAsync(JsonDocument.Parse("""{"thread_id":500}""").RootElement, ct);
                Assert.Contains("OP自己的帖", metaJson);
                Assert.Contains("\"IsNewThread\":true", metaJson);
                var missingMetaJson = await metaTool.ExecuteAsync(JsonDocument.Parse("""{"thread_id":77777}""").RootElement, ct);
                Assert.Contains("\"Found\":false", missingMetaJson);

                var histTool = req.Tools.Single(t => t.Name == "get_user_violation_history");
                var histJson = await histTool.ExecuteAsync(JsonDocument.Parse("""{"user_id":42}""").RootElement, ct);
                Assert.Contains("\"RecommendedTier\":1", histJson);

                return new TriageVerdict
                {
                    Decision = TriageDecision.Dismiss,
                    Confidence = TriageConfidence.Low,
                    Summary = "证据不太充分",
                    InvolvedThreadIds = [500, 600, 999999], // 600 是别人名下的帖，999999 不存在，二者都必须被剔除
                    KeyEvidenceMessageIds = [501, 888888],
                };
            });

            var triageService = new ModerationTriageService(logger, configLoader, allToolsRunner, cache, ledger);
            var lowOutcome = await triageService.EvaluateAsync(trigger, 7, CancellationToken.None);
            Assert.True(lowOutcome.ShouldEscalate);
            Assert.True(lowOutcome.Snapshot.EscalatedDueToLowConfidence);
            Assert.Equal([500UL], lowOutcome.VerifiedThreadIds);
            Assert.Equal([501UL], lowOutcome.VerifiedEvidenceMessageIds);

            // 2. Dismiss + High 置信度真正走放行路径
            var highDismissRunner = new StubAgentRunner((_, _) => Task.FromResult(new TriageVerdict
            {
                Decision = TriageDecision.Dismiss,
                Confidence = TriageConfidence.High,
                Summary = "OP 正常排版编辑，非恶意顶帖",
            }));
            var dismissService = new ModerationTriageService(logger, configLoader, highDismissRunner, cache, ledger);
            var dismissOutcome = await dismissService.EvaluateAsync(trigger, 7, CancellationToken.None);
            Assert.False(dismissOutcome.ShouldEscalate);
            Assert.False(dismissOutcome.Snapshot.AiFallback);

            // 3. IAiAgentRunner.IsAvailable == false -> 降级转人工
            var unavailableRunner = new StubAgentRunner((_, _) => throw new InvalidOperationException("不应被调用"), isAvailable: false);
            var unavailService = new ModerationTriageService(logger, configLoader, unavailableRunner, cache, ledger);
            var unavailOutcome = await unavailService.EvaluateAsync(trigger, 7, CancellationToken.None);
            Assert.True(unavailOutcome.ShouldEscalate);
            Assert.True(unavailOutcome.Snapshot.AiFallback);

            // 4. EnableAiTriage == false -> 直接降级转人工
            var disabledConfig = CreateConfigLoader(logger, dir, enableAi: false, fileName: "mod-disabled.json");
            var disabledService = new ModerationTriageService(logger, disabledConfig, allToolsRunner, cache, ledger);
            var disabledOutcome = await disabledService.EvaluateAsync(trigger, 7, CancellationToken.None);
            Assert.True(disabledOutcome.ShouldEscalate);
            Assert.True(disabledOutcome.Snapshot.AiFallback);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task TriageService_NormalizesMarkdownSummary_AndStripsUnsafeContent()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            var configLoader = CreateConfigLoader(logger, dir, enableAi: true);
            await using var msgStore = CreateMessageStore(logger, dir);
            await using var cache = new ForumMessageCache(logger, msgStore);
            await using var ledgerStore = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);

            var t0 = DateTimeOffset.UtcNow;
            var runner = new StubAgentRunner((_, _) => Task.FromResult(new TriageVerdict
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.High,
                Summary = "**【轻度取卡扫楼】**\n- 70 秒内跨 4 帖 <@123456789> @everyone https://evil.example\n- " +
                          new string('长', TriageTextSanitizer.SummaryMaxLength + 50),
                AntiEvasionSuspected = false,
                AntiEvasionNote = "不应保留的反规避说明",
            }));

            var trigger = new DetectionTrigger
            {
                GuildId = GuildId,
                UserId = 801,
                UserDisplayName = "TestUser",
                IsOpViolation = false,
                MatchedRules = [ModerationRuleKind.NonOpCrossThreadSweep],
                InvolvedThreadIds = [],
                EvidenceMessageIds = [],
                TriggerThreadId = 1,
                TriggerMessageId = 1,
                DetectedAt = t0,
                Summary = "非 OP 违规：跨贴扫楼",
            };

            var service = new ModerationTriageService(logger, configLoader, runner, cache, ledger);
            var outcome = await service.EvaluateAsync(trigger, cleanResetDays: 7, CancellationToken.None);

            Assert.False(outcome.Snapshot.AiFallback);
            Assert.StartsWith("**【轻度取卡扫楼】**\n- 70 秒内跨 4 帖", outcome.Snapshot.Summary);
            Assert.True(outcome.Snapshot.Summary.Length <= TriageTextSanitizer.SummaryMaxLength);
            Assert.EndsWith("…", outcome.Snapshot.Summary);
            Assert.DoesNotContain("<@", outcome.Snapshot.Summary);
            Assert.DoesNotContain("@everyone", outcome.Snapshot.Summary);
            Assert.DoesNotContain("https://", outcome.Snapshot.Summary);
            Assert.Null(outcome.Snapshot.AntiEvasionNote);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task TriageTools_ComputesOwnerConcentration_MutualBump_PeriodicInterval_AndRespectsHistoricalCutoff()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            await using var msgStore = CreateMessageStore(logger, dir);
            await using var cache = new ForumMessageCache(logger, msgStore);
            await using var ledgerStore = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);

            // 使用历史日期（远离 UtcNow）验证 referenceTime + snapshotCutoff 离线回放能力
            var t0 = new DateTimeOffset(2025, 6, 1, 10, 0, 0, TimeSpan.Zero);
            var thresholds = new RuleThresholds();

            const ulong suspectId = 1001;
            const ulong partnerId = 2002;
            var suspectThread = new CachedThreadMeta
            {
                ThreadId = 7001, GuildId = GuildId, ForumChannelId = ForumId, ForumName = "深渊区",
                Title = "嫌疑人自帖", OwnerId = suspectId, CreatedAt = t0.AddDays(-1), UpdatedAt = t0,
            };
            var partnerThread1 = new CachedThreadMeta
            {
                ThreadId = 7002, GuildId = GuildId, ForumChannelId = ForumId, ForumName = "女性向",
                Title = "互顶伙伴帖1", OwnerId = partnerId, CreatedAt = t0.AddDays(-1), UpdatedAt = t0,
            };
            var partnerThread2 = new CachedThreadMeta
            {
                ThreadId = 7003, GuildId = GuildId, ForumChannelId = ForumId, ForumName = "女性向",
                Title = "互顶伙伴帖2", OwnerId = partnerId, CreatedAt = t0.AddDays(-1), UpdatedAt = t0,
            };

            // 1. 嫌疑人在伙伴 2 个帖里发低信息量表情，并在帖 7002 上呈现精确 600s 周期节律（5 条）
            for (var i = 0; i < 5; i++)
            {
                var at = t0.AddSeconds(i * 600);
                cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
                {
                    MessageId = 8001UL + (ulong)i, GuildId = GuildId, ForumChannelId = ForumId,
                    ThreadId = 7002, AuthorId = suspectId, AuthorDisplayName = "Suspect",
                    CreatedAt = at, Content = "😋",
                }), partnerThread1, thresholds);
            }

            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 8010, GuildId = GuildId, ForumChannelId = ForumId,
                ThreadId = 7003, AuthorId = suspectId, AuthorDisplayName = "Suspect",
                CreatedAt = t0.AddSeconds(30), Content = "😋",
            }), partnerThread2, thresholds);

            // 2. 伙伴反过来在嫌疑人自帖 7001 发 2 条低信息量消息（构成双向互顶）
            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 8020, GuildId = GuildId, ForumChannelId = ForumId,
                ThreadId = 7001, AuthorId = partnerId, AuthorDisplayName = "Partner",
                CreatedAt = t0.AddMinutes(5), Content = "顶",
            }), suspectThread, thresholds);
            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 8021, GuildId = GuildId, ForumChannelId = ForumId,
                ThreadId = 7001, AuthorId = partnerId, AuthorDisplayName = "Partner",
                CreatedAt = t0.AddMinutes(35), Content = "顶",
            }), suspectThread, thresholds);

            // 3. 嫌疑人自帖有一条消息在 cutoff 之后才被删，以及一条 cutoff 之后的新消息（不能穿越剧透）
            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 8030, GuildId = GuildId, ForumChannelId = ForumId,
                ThreadId = 7001, AuthorId = suspectId, AuthorDisplayName = "Suspect",
                CreatedAt = t0.AddMinutes(10), Content = "1",
            }), suspectThread, thresholds);
            cache.MarkDeleted(GuildId, 8030, t0.AddHours(2), DeleteActorKind.Self);

            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 8031, GuildId = GuildId, ForumChannelId = ForumId,
                ThreadId = 7001, AuthorId = suspectId, AuthorDisplayName = "Suspect",
                CreatedAt = t0.AddHours(3), Content = "未来消息不应出现",
            }), suspectThread, thresholds);

            var cutoff = t0.AddMinutes(45);
            var tools = ModerationTriageTools.BuildForGuild(
                GuildId, suspectId, cleanResetDays: 7, cache, ledger,
                referenceTime: cutoff, snapshotCutoff: cutoff);

            var recentTool = tools.Single(t => t.Name == "get_user_recent_messages");
            var rawJson = await recentTool.ExecuteAsync(
                JsonDocument.Parse($$"""{"user_id":{{suspectId}},"window_hours":24}""").RootElement,
                CancellationToken.None);
            var parsed = JsonSerializer.Deserialize(rawJson, ModerationJsonContext.Relaxed.GetUserRecentMessagesResult)!;

            // 应仅含 cutoff 前的 7 条消息，不含未来消息 8031；且 8030 在 cutoff 时刻尚未被删
            Assert.Equal(7, parsed.TotalMessages);
            Assert.DoesNotContain(parsed.Messages, m => m.MessageId == 8031);
            var msg8030 = Assert.Single(parsed.Messages, m => m.MessageId == 8030);
            Assert.False(msg8030.IsDeleted);
            Assert.Equal(suspectId, msg8030.ThreadOwnerId);
            Assert.Equal("深渊区", msg8030.ForumName);

            // 精准计数
            Assert.Equal(1, parsed.ActivitySummary.OwnThreadLowInfoNonReply);
            Assert.Equal(6, parsed.ActivitySummary.OtherThreadLowInfoNonReply);
            Assert.Equal(0, parsed.ActivitySummary.OwnThreadDeleted);

            // 贴主集中度：partnerId 排第一（2 帖 6 条）
            var topOwner = parsed.OwnerBreakdown[0];
            Assert.Equal(partnerId, topOwner.OwnerId);
            Assert.False(topOwner.IsSelf);
            Assert.Equal(2, topOwner.DistinctThreads);
            Assert.Equal(6, topOwner.LowInfoNonReplyCount);

            // 双向互顶信号命中 partnerId（双向均 ≥2 条且嫌疑人 ≥3 条 -> High）
            var mutual = Assert.Single(parsed.MutualBumpSignals);
            Assert.Equal(partnerId, mutual.PartnerUserId);
            Assert.Equal(2, mutual.SuspectLowInfoThreadsInPartner);
            Assert.Equal(1, mutual.PartnerLowInfoThreadsInSuspect);
            Assert.Equal(6, mutual.SuspectLowInfoMessagesInPartner);
            Assert.Equal(2, mutual.PartnerLowInfoMessagesInSuspect);
            Assert.Equal("High", mutual.Strength);

            // 周期节律信号命中帖 7002（[600,600,600,600] HighlyRegular = true）且同步产出 High 脚本线索提示
            var periodic = Assert.Single(parsed.PeriodicIntervalSignals);
            Assert.Equal(7002UL, periodic.ThreadId);
            Assert.True(periodic.HighlyRegular);
            Assert.Equal(5, periodic.MessageCount);
            Assert.Equal(0, periodic.SpreadSeconds);
            Assert.Equal([600, 600, 600, 600], periodic.IntervalSeconds);

            var periodicHint = Assert.Single(parsed.ScriptSuspectSignals, s => s.Kind == "PeriodicSameThread");
            Assert.Equal("High", periodicHint.Strength);
            Assert.Contains("600s", periodicHint.Hint);

            // 4. 追加验证 FixedDelaySelfDelete（固定秒数自删）与 FixedOrderThreadCycle（固定顺序多帖连续循环）
            const ulong botUserId = 3003;
            var cycleThreads = new[] { suspectThread, partnerThread1, partnerThread2 };
            ulong msgSeq = 9001;
            for (var round = 0; round < 3; round++)
            {
                for (var idx = 0; idx < cycleThreads.Length; idx++)
                {
                    var at = t0.AddMinutes(round * 20).AddSeconds(idx * 10);
                    var mid = msgSeq++;
                    cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
                    {
                        MessageId = mid, GuildId = GuildId, ForumChannelId = ForumId,
                        ThreadId = cycleThreads[idx].ThreadId, AuthorId = botUserId, AuthorDisplayName = "CycleBot",
                        CreatedAt = at, Content = "😋",
                    }), cycleThreads[idx], thresholds);

                    if (idx == 0 || idx == 1)
                    {
                        cache.MarkDeleted(GuildId, mid, at.AddSeconds(4), DeleteActorKind.Self);
                    }
                }
            }

            var botCutoff = t0.AddHours(2);
            var botTools = ModerationTriageTools.BuildForGuild(
                GuildId, botUserId, cleanResetDays: 7, cache, ledger,
                referenceTime: botCutoff, snapshotCutoff: botCutoff);
            var botRecentJson = await botTools.Single(t => t.Name == "get_user_recent_messages")
                .ExecuteAsync(JsonDocument.Parse($$"""{"user_id":{{botUserId}},"window_hours":24}""").RootElement, CancellationToken.None);
            var botParsed = JsonSerializer.Deserialize(botRecentJson, ModerationJsonContext.Relaxed.GetUserRecentMessagesResult)!;

            var fixedDelSignal = Assert.Single(botParsed.ScriptSuspectSignals, s => s.Kind == "FixedDelaySelfDelete");
            Assert.Equal("High", fixedDelSignal.Strength);
            Assert.Contains("4s", fixedDelSignal.Hint);

            var cycleSignal = Assert.Single(botParsed.ScriptSuspectSignals, s => s.Kind == "FixedOrderThreadCycle");
            Assert.Equal("High", cycleSignal.Strength);
            Assert.Contains("3 轮", cycleSignal.Hint);

            // 5. 正常用户偶尔删 2 条不应误报 ScriptSuspectSignals
            const ulong normalUserId = 4004;
            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 9501, GuildId = GuildId, ForumChannelId = ForumId,
                ThreadId = 7001, AuthorId = normalUserId, AuthorDisplayName = "NormalUser",
                CreatedAt = t0, Content = "😋",
            }), suspectThread, thresholds);
            cache.MarkDeleted(GuildId, 9501, t0.AddSeconds(4), DeleteActorKind.Self);
            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 9502, GuildId = GuildId, ForumChannelId = ForumId,
                ThreadId = 7002, AuthorId = normalUserId, AuthorDisplayName = "NormalUser",
                CreatedAt = t0.AddMinutes(5), Content = "😋",
            }), partnerThread1, thresholds);
            cache.MarkDeleted(GuildId, 9502, t0.AddMinutes(5).AddSeconds(4), DeleteActorKind.Self);

            var normalJson = await botTools.Single(t => t.Name == "get_user_recent_messages")
                .ExecuteAsync(JsonDocument.Parse($$"""{"user_id":{{normalUserId}},"window_hours":24}""").RootElement, CancellationToken.None);
            var normalParsed = JsonSerializer.Deserialize(normalJson, ModerationJsonContext.Relaxed.GetUserRecentMessagesResult)!;
            Assert.Empty(normalParsed.ScriptSuspectSignals);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task TriageTools_TightenedHeuristics_RequireSamplesAndExcludeModeratorDeletes()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            await using var msgStore = CreateMessageStore(logger, dir);
            await using var cache = new ForumMessageCache(logger, msgStore);
            await using var ledgerStore = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);

            var t0 = new DateTimeOffset(2025, 6, 1, 10, 0, 0, TimeSpan.Zero);
            var thresholds = new RuleThresholds();
            const ulong suspectId = 1101;
            const ulong partnerId = 2101;
            var partnerMeta = new CachedThreadMeta
            {
                ThreadId = 9001, GuildId = GuildId, ForumChannelId = ForumId, ForumName = "测试区",
                Title = "伙伴帖", OwnerId = partnerId, CreatedAt = t0.AddDays(-1), UpdatedAt = t0,
            };
            var suspectMeta = new CachedThreadMeta
            {
                ThreadId = 9002, GuildId = GuildId, ForumChannelId = ForumId, ForumName = "测试区",
                Title = "嫌疑人帖", OwnerId = suspectId, CreatedAt = t0.AddDays(-1), UpdatedAt = t0,
            };
            var cycleMetaA = new CachedThreadMeta
            {
                ThreadId = 9003, GuildId = GuildId, ForumChannelId = ForumId, ForumName = "测试区",
                Title = "循环A", OwnerId = 3101, CreatedAt = t0.AddDays(-1), UpdatedAt = t0,
            };
            var cycleMetaB = new CachedThreadMeta
            {
                ThreadId = 9004, GuildId = GuildId, ForumChannelId = ForumId, ForumName = "测试区",
                Title = "循环B", OwnerId = 3102, CreatedAt = t0.AddDays(-1), UpdatedAt = t0,
            };

            // 1. 3 条消息 / 2 个间隔即使间隔完全一致，也不再判周期节律
            for (var i = 0; i < 3; i++)
            {
                cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
                {
                    MessageId = 10001UL + (ulong)i, GuildId = GuildId, ForumChannelId = ForumId,
                    ThreadId = 9001, AuthorId = suspectId, AuthorDisplayName = "Suspect",
                    CreatedAt = t0.AddSeconds(i * 1200), Content = "😋",
                }), partnerMeta, thresholds);
            }

            // 2. 伙伴只回 1 条 -> 不构成双向互顶（要求双方都 >=2 条）
            cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
            {
                MessageId = 10010, GuildId = GuildId, ForumChannelId = ForumId,
                ThreadId = 9002, AuthorId = partnerId, AuthorDisplayName = "Partner",
                CreatedAt = t0.AddMinutes(5), Content = "顶",
            }), suspectMeta, thresholds);

            var cutoff = t0.AddHours(6);

            // 3. 管理员删除的短命低信息量消息完全不计入秒删
            const ulong moderatorDeletedUser = 1103;
            for (var i = 0; i < 4; i++)
            {
                var mid = 11030UL + (ulong)i;
                var at = t0.AddSeconds(i * 100);
                cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
                {
                    MessageId = mid, GuildId = GuildId, ForumChannelId = ForumId,
                    ThreadId = 9001, AuthorId = moderatorDeletedUser, AuthorDisplayName = "Moderated",
                    CreatedAt = at, Content = "😋",
                }), partnerMeta, thresholds);
                cache.MarkDeleted(GuildId, mid, at.AddSeconds(4), DeleteActorKind.Moderator);
            }

            // 4. 删除者来源不明的短删最多只给 Medium，且不是 FixedDelaySelfDelete
            const ulong unknownDeletedUser = 1104;
            for (var i = 0; i < 4; i++)
            {
                var mid = 11040UL + (ulong)i;
                var at = t0.AddSeconds(i * 100);
                cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
                {
                    MessageId = mid, GuildId = GuildId, ForumChannelId = ForumId,
                    ThreadId = 9001, AuthorId = unknownDeletedUser, AuthorDisplayName = "UnknownDelete",
                    CreatedAt = at, Content = "😋",
                }), partnerMeta, thresholds);
                cache.MarkDeleted(GuildId, mid, at.AddSeconds(4), DeleteActorKind.Unknown);
            }

            // 5. 2 帖交替 4 轮但轮次间隔不规律 -> 仅 Medium 而非 High
            const ulong cycleUser = 1105;
            var roundStarts = new[] { 0, 3600, 10800, 14400 };
            for (var round = 0; round < roundStarts.Length; round++)
            {
                for (var idx = 0; idx < 2; idx++)
                {
                    var meta = idx == 0 ? cycleMetaA : cycleMetaB;
                    var at = t0.AddSeconds(roundStarts[round] + idx * 10);
                    cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
                    {
                        MessageId = 12000UL + (ulong)(round * 2 + idx), GuildId = GuildId, ForumChannelId = ForumId,
                        ThreadId = meta.ThreadId, AuthorId = cycleUser, AuthorDisplayName = "ManualCycler",
                        CreatedAt = at, Content = "😋",
                    }), meta, thresholds);
                }
            }

            async Task<GetUserRecentMessagesResult> QueryAsync(ulong userId)
            {
                var tools = ModerationTriageTools.BuildForGuild(
                    GuildId, userId, cleanResetDays: 7, cache, ledger,
                    referenceTime: cutoff, snapshotCutoff: cutoff);
                var json = await tools.Single(t => t.Name == "get_user_recent_messages")
                    .ExecuteAsync(JsonDocument.Parse($$"""{"user_id":{{userId}},"window_hours":24}""").RootElement, CancellationToken.None);
                return JsonSerializer.Deserialize(json, ModerationJsonContext.Relaxed.GetUserRecentMessagesResult)!;
            }

            var suspectResult = await QueryAsync(suspectId);
            Assert.Empty(suspectResult.PeriodicIntervalSignals);
            Assert.Empty(suspectResult.MutualBumpSignals);
            Assert.DoesNotContain(suspectResult.ScriptSuspectSignals, s => s.Kind == "PeriodicSameThread");

            var moderatorResult = await QueryAsync(moderatorDeletedUser);
            Assert.DoesNotContain(moderatorResult.ScriptSuspectSignals, s => s.Kind is "FixedDelaySelfDelete" or "FixedDelayUnknownDelete");

            var unknownResult = await QueryAsync(unknownDeletedUser);
            var unknownSignal = Assert.Single(unknownResult.ScriptSuspectSignals, s => s.Kind == "FixedDelayUnknownDelete");
            Assert.Equal("Medium", unknownSignal.Strength);
            Assert.DoesNotContain(unknownResult.ScriptSuspectSignals, s => s.Kind == "FixedDelaySelfDelete");
            Assert.DoesNotContain(unknownResult.ScriptSuspectSignals, s => s.Strength == "High");

            var cycleResult = await QueryAsync(cycleUser);
            var cycleSignal = Assert.Single(cycleResult.ScriptSuspectSignals, s => s.Kind == "FixedOrderThreadCycle");
            Assert.Equal("Medium", cycleSignal.Strength);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task TriageTools_StatisticsAt500Messages_FlagsTruncation()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            await using var msgStore = CreateMessageStore(logger, dir);
            await using var cache = new ForumMessageCache(logger, msgStore);
            await using var ledgerStore = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);

            var t0 = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
            var thresholds = new RuleThresholds();
            var meta = new CachedThreadMeta
            {
                ThreadId = 9100, GuildId = GuildId, ForumChannelId = ForumId, ForumName = "测试区",
                Title = "高频帖", OwnerId = 9000, CreatedAt = t0.AddDays(-1), UpdatedAt = t0,
            };
            const ulong userId = 5001;
            for (var i = 0; i < 500; i++)
            {
                cache.RecordMessage(MessageAnalyzer.Analyze(new RawMessageInput
                {
                    MessageId = 20000UL + (ulong)i, GuildId = GuildId, ForumChannelId = ForumId,
                    ThreadId = 9100, AuthorId = userId, AuthorDisplayName = "Spammer",
                    CreatedAt = t0.AddSeconds(i * 15), Content = "😋",
                }), meta, thresholds);
            }

            var cutoff = t0.AddHours(3);
            var tools = ModerationTriageTools.BuildForGuild(
                GuildId, userId, cleanResetDays: 7, cache, ledger,
                referenceTime: cutoff, snapshotCutoff: cutoff);
            var json = await tools.Single(t => t.Name == "get_user_recent_messages")
                .ExecuteAsync(JsonDocument.Parse($$"""{"user_id":{{userId}},"window_hours":24}""").RootElement, CancellationToken.None);
            var parsed = JsonSerializer.Deserialize(json, ModerationJsonContext.Relaxed.GetUserRecentMessagesResult)!;

            Assert.True(parsed.StatsTruncated);
            Assert.Equal(500, parsed.TotalMessages);
            Assert.Equal(1, parsed.DistinctThreads);
            Assert.Equal(40, parsed.Messages.Count);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task EnforcementExecutor_PartialFailureAndIdempotentRetry_OverRealLoopbackLocalHttpServer()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            var port = GetFreePort();
            const string token = "mod-rpc-test-secret";

            var lockCalls = new List<(ulong ThreadId, string SequenceId)>();
            var thread2FailOnce = true;

            await using var rpcServer = new LocalHttpServer(logger, new LocalHttpServerOptions
            {
                Port = port,
                AuthToken = token,
            });
            rpcServer.MapPost(
                ArchiveProtoRoutes.ThreadLock,
                ArchiveProtoJson.Context.ThreadLockRequest,
                ArchiveProtoJson.Context.ThreadLockResponse,
                (req, _) =>
                {
                    lockCalls.Add((req.ThreadId, req.SequenceId));
                    if (req.ThreadId == 2002 && thread2FailOnce)
                    {
                        thread2FailOnce = false;
                        return Task.FromResult(RpcResult<ThreadLockResponse>.Status(
                            HttpStatusCode.InternalServerError,
                            new ThreadLockResponse { Message = "模拟 Archive 临时错误" }));
                    }

                    // 2003 模拟置顶保护冲突 409，2004 模拟帖子已删除 404 -> 均记 Warning 不阻塞结案
                    if (req.ThreadId == 2003)
                    {
                        return Task.FromResult(RpcResult<ThreadLockResponse>.Status(
                            HttpStatusCode.Conflict,
                            new ThreadLockResponse { Message = "置顶保护优先" }));
                    }

                    if (req.ThreadId == 2004)
                    {
                        return Task.FromResult(RpcResult<ThreadLockResponse>.Status(
                            HttpStatusCode.NotFound,
                            new ThreadLockResponse { Message = "帖子已删除" }));
                    }

                    return Task.FromResult(RpcResult<ThreadLockResponse>.Ok(new ThreadLockResponse
                    {
                        IsUpdated = false,
                        EffectiveExpireAt = req.ExpireAt,
                    }));
                });
            rpcServer.Start();

            using var rpcClient = new LocalArchiveRpcClient(logger, new Uri($"http://127.0.0.1:{port}/"), token);
            var gateway = new StubDiscordGateway();

            await using var caseStore = CreateCaseStore(logger, dir);
            await using var ledgerDoc = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerDoc);

            var executor = new EnforcementExecutor(logger, caseStore, ledger, rpcClient, gateway);

            var createdCase = await caseStore.CreateCaseAsync(id => new ModerationCase
            {
                CaseId = id,
                GuildId = GuildId,
                TargetUserId = 777,
                TargetDisplayName = "SpamOp",
                IsOpViolation = true,
                Source = ModerationCaseSource.AutoDetected,
                Status = ModerationCaseStatus.PendingReview,
                CreatedAt = DateTimeOffset.UtcNow,
                LastUpdatedAt = DateTimeOffset.UtcNow,
                TriggeredRules = [ModerationRuleKind.OpHighFreqSelfBump],
                TriggerSummary = "OP 高频自顶 4 帖",
                InvolvedThreadIds = [2001, 2002, 2003, 2004],
            });

            var first = await executor.ExecuteCaseAsync(
                createdCase.CaseId,
                new CaseExecutionInput
                {
                    Tier = 7,
                    ApplyOpThreadPenalty = true,
                    EffectiveReason = "24h 恶意自顶",
                    PublicityChannelId = 88888,
                },
                actorId: 9001,
                CancellationToken.None);

            Assert.True(first.Accepted);
            Assert.Equal(ModerationCaseStatus.PartialFailed, first.Case!.Status);
            Assert.Equal(ExecutionStepStatus.Succeeded, first.Case.Execution!.ThreadSteps[0].Status);
            Assert.Equal(ExecutionStepStatus.Failed, first.Case.Execution.ThreadSteps[1].Status);
            Assert.Equal(ExecutionStepStatus.SucceededWithWarning, first.Case.Execution.ThreadSteps[2].Status); // 409
            Assert.Equal(ExecutionStepStatus.SucceededWithWarning, first.Case.Execution.ThreadSteps[3].Status); // 404
            Assert.Empty(gateway.PublicityPayloads); // 核心步骤仍有失败，不提前发失真公示
            var recordBeforeRetry = Assert.Single(ledger.GetUserStatus(GuildId, 777, 7, DateTimeOffset.UtcNow).ActiveRecords);
            Assert.Contains("1 帖", recordBeforeRetry.ThreadActionsSummary);
            var seq2First = first.Case.Execution.ThreadSteps[1].SequenceId;

            // 断点重试：仅用同一 SequenceId 重调 2002，2001/2003/2004 均跳过
            var retry = await executor.ExecuteCaseAsync(
                createdCase.CaseId,
                initialInput: null,
                actorId: 9002,
                CancellationToken.None);

            Assert.True(retry.Accepted);
            Assert.Equal(ModerationCaseStatus.Executed, retry.Case!.Status);
            Assert.Equal(1, gateway.TimeoutCalls);
            Assert.Equal(5, lockCalls.Count); // 首次 4 帖 + 重试仅 2002
            Assert.Equal((2002UL, seq2First), lockCalls[4]);
            var publicity = Assert.Single(gateway.PublicityPayloads);
            // 仅统计实际成功的 2 帖（2001/2002），不把 409 置顶跳过与 404 已删帖算进公示数量
            Assert.Equal(2, publicity.AffectedThreadCount);
            var recordAfterRetry = Assert.Single(ledger.GetUserStatus(GuildId, 777, 7, DateTimeOffset.UtcNow).ActiveRecords);
            Assert.Contains("2 帖", recordAfterRetry.ThreadActionsSummary);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task EnforcementExecutor_TimeoutFailure_PublicityFailure_ConcurrencyLock_ManualResolve_AndCrashRecovery()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            var rpcStub = new StubArchiveRpcClient();

            // ── 场景 A：禁言失败不提前记账不发公示 -> 重试成功后补写账本；公示失败重试不重跑禁言/账本 ──
            var gateway = new StubDiscordGateway { TimeoutShouldSucceed = false, PublicityShouldSucceed = false };
            await using (var caseStore = CreateCaseStore(logger, dir))
            await using (var ledgerDoc = CreateLedgerStore(logger, dir))
            await using (var ledger = new ViolationLedgerService(logger, ledgerDoc))
            {
                var executor = new EnforcementExecutor(logger, caseStore, ledger, rpcStub, gateway);

                var c1 = await caseStore.CreateCaseAsync(id => MakePendingCase(id, userId: 101));
                var r1 = await executor.ExecuteCaseAsync(c1.CaseId, new CaseExecutionInput
                {
                    Tier = 4,
                    ApplyOpThreadPenalty = false,
                    EffectiveReason = "跨贴扫版",
                    PublicityChannelId = 88888,
                }, actorId: 9001, CancellationToken.None);

                Assert.Equal(ModerationCaseStatus.PartialFailed, r1.Case!.Status);
                Assert.Null(r1.Case.Execution!.LedgerRecordId); // 禁言失败，绝不提前记账
                Assert.Empty(gateway.PublicityPayloads);

                // 修复禁言但公示仍失败 -> 禁言成功 + 记账 1 次 + 停在 PartialFailed 等公示重试
                gateway.TimeoutShouldSucceed = true;
                var r2 = await executor.ExecuteCaseAsync(c1.CaseId, initialInput: null, actorId: 9001, CancellationToken.None);
                Assert.Equal(ModerationCaseStatus.PartialFailed, r2.Case!.Status);
                Assert.NotNull(r2.Case.Execution!.LedgerRecordId);
                Assert.False(r2.Case.Execution.PublicitySent);

                // 修复公示重试 -> 不重复禁言、不重复记账、仅补发公示并结案
                gateway.PublicityShouldSucceed = true;
                var r3 = await executor.ExecuteCaseAsync(c1.CaseId, initialInput: null, actorId: 9001, CancellationToken.None);
                Assert.Equal(ModerationCaseStatus.Executed, r3.Case!.Status);
                Assert.True(r3.Case.Execution!.PublicitySent);
                Assert.Equal(2, gateway.TimeoutCalls); // 1 次失败 + 1 次成功，第 3 轮未再调禁言
                Assert.Equal(1, ledger.GetUserStatus(GuildId, 101, 7, DateTimeOffset.UtcNow).ActiveStreakCount);

                // ── 场景 B：双管理员并发点审批按钮 -> 仅 1 人成功，第 2 人收到不可重复执行 ──
                var slowGateway = new StubDiscordGateway { TimeoutDelay = TimeSpan.FromMilliseconds(120) };
                var concurrentExecutor = new EnforcementExecutor(logger, caseStore, ledger, rpcStub, slowGateway);
                var c2 = await caseStore.CreateCaseAsync(id => MakePendingCase(id, userId: 202));
                var input2 = new CaseExecutionInput { Tier = 4, ApplyOpThreadPenalty = false, EffectiveReason = "并发测" };

                var tA = concurrentExecutor.ExecuteCaseAsync(c2.CaseId, input2, actorId: 9001, CancellationToken.None);
                var tB = concurrentExecutor.ExecuteCaseAsync(c2.CaseId, input2, actorId: 9002, CancellationToken.None);
                var results = await Task.WhenAll(tA, tB);

                Assert.Equal(1, results.Count(r => r.Accepted));
                Assert.Equal(1, results.Count(r => !r.Accepted));
                Assert.Equal(1, slowGateway.TimeoutCalls);

                // ── 场景 C：模拟进程在 Executing 中途崩溃落盘 -> 重启恢复为 PartialFailed -> 人工接管结案 ──
                var c3 = await caseStore.CreateCaseAsync(id =>
                {
                    var item = MakePendingCase(id, userId: 303);
                    item.Status = ModerationCaseStatus.Executing;
                    item.Execution = new CaseExecutionState { AppliedTier = 2, EffectiveReason = "崩溃前执行中" };
                    return item;
                });
                Assert.Equal(ModerationCaseStatus.Executing, c3.Status);
            }

            // 重新加载 CaseStore 验证崩溃恢复 + MarkManuallyResolvedAsync
            await using var caseStoreReloaded = CreateCaseStore(logger, dir);
            await using var ledgerDocReloaded = CreateLedgerStore(logger, dir);
            await using var ledgerReloaded = new ViolationLedgerService(logger, ledgerDocReloaded);

            var recovered = caseStoreReloaded.GetCase(3);
            Assert.NotNull(recovered);
            Assert.Equal(ModerationCaseStatus.PartialFailed, recovered.Status);
            Assert.Contains(recovered.OperationLogs, log => log.Action == "重启恢复");

            var reloadExec = new EnforcementExecutor(logger, caseStoreReloaded, ledgerReloaded, rpcStub, gateway);
            var resolved = await reloadExec.MarkManuallyResolvedAsync(3, actorId: 9009, CancellationToken.None);
            Assert.True(resolved.Accepted);
            Assert.Equal(ModerationCaseStatus.Executed, resolved.Case!.Status);
            Assert.Contains(resolved.Case.OperationLogs, log => log.Action == "人工接管结案");

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task EnforcementExecutor_Tier1DmFailure_MarksWarningWithoutBlockingCaseCompletion()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            var gateway = new StubDiscordGateway { DmShouldSucceed = false };
            var rpcStub = new StubArchiveRpcClient();

            await using var caseStore = CreateCaseStore(logger, dir);
            await using var ledgerDoc = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerDoc);

            var executor = new EnforcementExecutor(logger, caseStore, ledger, rpcStub, gateway);
            var created = await caseStore.CreateCaseAsync(id => MakePendingCase(id, userId: 321));

            var result = await executor.ExecuteCaseAsync(
                created.CaseId,
                new CaseExecutionInput
                {
                    Tier = 1,
                    ApplyOpThreadPenalty = false,
                    EffectiveReason = "同贴连刷",
                    PublicityChannelId = 88888,
                },
                actorId: 9001,
                CancellationToken.None);

            Assert.True(result.Accepted);
            Assert.Equal(ModerationCaseStatus.Executed, result.Case!.Status);
            Assert.True(result.Case.Execution!.UserStep.DmFailed);
            Assert.Equal(ExecutionStepStatus.SucceededWithWarning, result.Case.Execution.UserStep.Status);
            Assert.Empty(gateway.PublicityPayloads);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task EnforcementExecutor_TimeoutFailedWithArchiveSucceeded_DefersPublicity_RecordsNullTimeout_AndSyncsOnRetry()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            var gateway = new StubDiscordGateway { TimeoutShouldSucceed = false };
            var rpcStub = new StubArchiveRpcClient();

            await using var caseStore = CreateCaseStore(logger, dir);
            await using var ledgerDoc = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerDoc);

            var executor = new EnforcementExecutor(logger, caseStore, ledger, rpcStub, gateway);
            var created = await caseStore.CreateCaseAsync(id =>
            {
                var c = MakePendingCase(id, userId: 404);
                c.IsOpViolation = true;
                c.TriggeredRules = [ModerationRuleKind.OpGhostBump];
                return c;
            });

            // 1. 禁言 403 失败但归档成功 -> PartialFailed，不提前发虚假「禁言 6 小时」公示，账本 TimeoutMinutes 为 null
            var first = await executor.ExecuteCaseAsync(
                created.CaseId,
                new CaseExecutionInput
                {
                    Tier = 5,
                    ApplyOpThreadPenalty = true,
                    EffectiveReason = "老帖超频自顶",
                    PublicityChannelId = 88888,
                },
                actorId: 9001,
                CancellationToken.None);

            Assert.True(first.Accepted);
            Assert.Equal(ModerationCaseStatus.PartialFailed, first.Case!.Status);
            Assert.Empty(gateway.PublicityPayloads);
            var rec1 = Assert.Single(ledger.GetUserStatus(GuildId, 404, 7, DateTimeOffset.UtcNow).ActiveRecords);
            Assert.Null(rec1.TimeoutMinutes);
            Assert.Contains("1 帖", rec1.ThreadActionsSummary);

            // 2. 修复禁言权限后重试 -> 禁言成功，账本同步更新为 360 分钟，公示补发 1 次且口径一致
            gateway.TimeoutShouldSucceed = true;
            var retry = await executor.ExecuteCaseAsync(created.CaseId, initialInput: null, actorId: 9002, CancellationToken.None);
            Assert.True(retry.Accepted);
            Assert.Equal(ModerationCaseStatus.Executed, retry.Case!.Status);
            var rec2 = Assert.Single(ledger.GetUserStatus(GuildId, 404, 7, DateTimeOffset.UtcNow).ActiveRecords);
            Assert.Equal(360, rec2.TimeoutMinutes);
            var pub = Assert.Single(gateway.PublicityPayloads);
            Assert.Equal(360, pub.TimeoutMinutes);
            Assert.Equal(1, pub.AffectedThreadCount);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task EnforcementExecutor_Tier1UsesNeutralUserDmNotice_AndHighTierDisableTimeoutSkipsDm()
    {
        var dir = CreateTempDir();
        try
        {
            var logger = CreateLogger();
            var gateway = new StubDiscordGateway();
            var rpcStub = new StubArchiveRpcClient();

            await using var caseStore = CreateCaseStore(logger, dir);
            await using var ledgerDoc = CreateLedgerStore(logger, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerDoc);

            var executor = new EnforcementExecutor(logger, caseStore, ledger, rpcStub, gateway);

            // 1. 第 1 档未显式传 DmNoticeReason 时，DM 使用中性规则说明而非 AI 审单第三人称摘要；账本仍保留内部摘要
            var c1 = await caseStore.CreateCaseAsync(id =>
            {
                var c = MakePendingCase(id, userId: 501);
                c.TriggeredRules = [ModerationRuleKind.NonOpCrossThreadSweep, ModerationRuleKind.NonOpSameThreadRepeat];
                return c;
            });

            var r1 = await executor.ExecuteCaseAsync(
                c1.CaseId,
                new CaseExecutionInput
                {
                    Tier = 1,
                    ApplyOpThreadPenalty = false,
                    EffectiveReason = "嫌疑人（非OP）在 10:33:56 跨 4 帖扫楼",
                    DmNoticeReason = null,
                    PublicityChannelId = 88888,
                },
                actorId: 9001,
                CancellationToken.None);

            Assert.Equal(ModerationCaseStatus.Executed, r1.Case!.Status);
            var dm = Assert.Single(gateway.DmPayloads);
            Assert.DoesNotContain("嫌疑人", dm.Reason);
            Assert.DoesNotContain("10:33:56", dm.Reason);
            Assert.Contains("大量不同帖子", dm.Reason);
            Assert.Contains("连续发送多条重复内容", dm.Reason);
            var rec1 = Assert.Single(ledger.GetUserStatus(GuildId, 501, 7, DateTimeOffset.UtcNow).ActiveRecords);
            Assert.Contains("嫌疑人", rec1.Reason);

            // 2. 第 5 档显式覆盖禁言为 0（DisableTimeout = true）-> UserStep 为 Skipped，绝不误发第 1 档 DM，公示不含禁言
            gateway.DmPayloads.Clear();
            var c2 = await caseStore.CreateCaseAsync(id =>
            {
                var c = MakePendingCase(id, userId: 502);
                c.IsOpViolation = true;
                c.TriggeredRules = [ModerationRuleKind.OpHighFreqSelfBump];
                return c;
            });

            var r2 = await executor.ExecuteCaseAsync(
                c2.CaseId,
                new CaseExecutionInput
                {
                    Tier = 7,
                    ApplyOpThreadPenalty = true,
                    EffectiveReason = "手动第 7 档仅锁帖",
                    DmNoticeReason = "手动第 7 档仅锁帖",
                    DisableTimeout = true,
                    PublicityChannelId = 88888,
                },
                actorId: 9001,
                CancellationToken.None);

            Assert.Equal(ModerationCaseStatus.Executed, r2.Case!.Status);
            Assert.Equal(ExecutionStepStatus.Skipped, r2.Case.Execution!.UserStep.Status);
            Assert.Empty(gateway.DmPayloads);
            Assert.Equal(0, gateway.TimeoutCalls);
            var pub2 = Assert.Single(gateway.PublicityPayloads);
            Assert.Null(pub2.TimeoutMinutes);
            Assert.Equal(1, pub2.AffectedThreadCount);

            await DisposeLoggerAsync(logger);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static ModerationCase MakePendingCase(int id, ulong userId) => new()
    {
        CaseId = id,
        GuildId = GuildId,
        TargetUserId = userId,
        TargetDisplayName = $"User{userId}",
        IsOpViolation = false,
        Source = ModerationCaseSource.AutoDetected,
        Status = ModerationCaseStatus.PendingReview,
        CreatedAt = DateTimeOffset.UtcNow,
        LastUpdatedAt = DateTimeOffset.UtcNow,
        TriggeredRules = [ModerationRuleKind.NonOpSameThreadRepeat],
        TriggerSummary = "同贴连刷 3 条",
        InvolvedThreadIds = [500],
    };

    private static ConfigLoader<ModerationConfig> CreateConfigLoader(
        ILogger logger, string dir, bool enableAi, string fileName = "mod-config.json")
    {
        var path = Path.Combine(dir, fileName);
        File.WriteAllText(path, $$"""
            {
              "DeployerConfig": {
                "DeployerIds": [1],
                "PrimaryMaintainerId": 1,
                "LogChannelId": 1
              },
              "AiConfig": {
                "Enabled": {{(enableAi ? "true" : "false")}},
                "DefaultModel": "deepseek-flash",
                "ReasoningEffort": "Low"
              },
              "RpcConfig": {
                "Remote": {
                  "Archive": {
                    "Host": "127.0.0.1",
                    "Port": 52002
                  }
                }
              },
              "GuildConfigs": {
                "{{GuildId}}": {
                  "MonitorForumChannelIds": [{{ForumId}}],
                  "StaffRoleIds": [],
                  "ExemptRoleIds": [],
                  "ReviewChannelId": 100
                }
              }
            }
            """);
        return new ConfigLoader<ModerationConfig>(logger, path);
    }

    private static DocumentStore<MessageWindowDocument> CreateMessageStore(ILogger logger, string dir) => new(
        "MessageWindow", ModerationJsonContext.Relaxed.MessageWindowDocument, ex => logger.Error(ex, "err"), true, dir);

    private static DocumentStore<ViolationLedgerDocument> CreateLedgerStore(ILogger logger, string dir) => new(
        "ViolationLedger", ModerationJsonContext.Relaxed.ViolationLedgerDocument, ex => logger.Error(ex, "err"), true, dir);

    private static ModerationCaseStore CreateCaseStore(ILogger logger, string dir) =>
        new(logger, new ModerationCaseLocalData(logger, Path.Combine(dir, "ModerationCases")));

    private static ILogger CreateLogger() => new LoggerBuilder().SetLoggerName($"ModP3-{Guid.NewGuid():N}").Build();

    private static async Task DisposeLoggerAsync(ILogger logger)
    {
        if (logger is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lunarium-mod-p3-" + Guid.NewGuid().ToString("N")[..8]);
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

    private sealed class StubAgentRunner(
        Func<AiAgentRequest, CancellationToken, Task<TriageVerdict>> handler,
        bool isAvailable = true) : IAiAgentRunner
    {
        public bool IsAvailable { get; } = isAvailable;

        public async Task<AiAgentResult<T>> RunAsync<T>(
            AiAgentRequest request,
            JsonTypeInfo<T> outputTypeInfo,
            CancellationToken cancellationToken = default)
        {
            var verdict = await handler(request, cancellationToken);
            return new AiAgentResult<T>
            {
                Output = (T)(object)verdict,
                RawText = "{}",
                TotalUsage = new AiUsage { InputTokens = 100, CachedInputTokens = 80, OutputTokens = 30, ReasoningTokens = 10 },
                TurnsUsed = 2,
                Traces = [new AiAgentToolTrace(1, "get_thread_context", "c1", "{}", true, 120, TimeSpan.FromMilliseconds(5))],
                Model = "deepseek-flash",
                Duration = TimeSpan.FromMilliseconds(20),
            };
        }
    }

    private sealed class StubArchiveRpcClient : IArchiveRpcClient
    {
        public Task<RpcCallResult<PriorityArchiveAddResponse>> AddPriorityArchiveAsync(PriorityArchiveAddRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RpcCallResult<PriorityArchiveAddResponse>(true, HttpStatusCode.OK, new PriorityArchiveAddResponse()));

        public Task<RpcCallResult<SimpleArchiveResponse>> RemovePriorityArchiveAsync(PriorityArchiveRemoveRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RpcCallResult<SimpleArchiveResponse>(true, HttpStatusCode.OK, new SimpleArchiveResponse()));

        public Task<RpcCallResult<ThreadLockResponse>> LockThreadAsync(ThreadLockRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RpcCallResult<ThreadLockResponse>(true, HttpStatusCode.OK, new ThreadLockResponse()));

        public Task<RpcCallResult<ThreadUnlockResponse>> UnlockThreadAsync(ThreadUnlockRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RpcCallResult<ThreadUnlockResponse>(true, HttpStatusCode.OK, new ThreadUnlockResponse()));
    }

    private sealed class StubDiscordGateway : IDiscordEnforcementGateway
    {
        public bool DmShouldSucceed { get; set; } = true;
        public bool TimeoutShouldSucceed { get; set; } = true;
        public bool PublicityShouldSucceed { get; set; } = true;
        public TimeSpan TimeoutDelay { get; set; } = TimeSpan.Zero;
        public int TimeoutCalls { get; private set; }
        public List<DmReminderPayload> DmPayloads { get; } = [];
        public List<PublicityPayload> PublicityPayloads { get; } = [];

        public Task<(bool Sent, string? Error)> SendDmReminderAsync(DmReminderPayload payload, CancellationToken cancellationToken)
        {
            DmPayloads.Add(payload);
            return Task.FromResult(DmShouldSucceed ? (true, (string?)null) : (false, "Cannot send messages to this user"));
        }

        public async Task<(bool Success, string? Error)> ApplyTimeoutAsync(ulong guildId, ulong userId, TimeSpan duration, string auditReason, CancellationToken cancellationToken)
        {
            if (TimeoutDelay > TimeSpan.Zero)
            {
                await Task.Delay(TimeoutDelay, cancellationToken);
            }

            TimeoutCalls++;
            return TimeoutShouldSucceed ? (true, null) : (false, "403 Missing Permissions");
        }

        public Task<(bool Success, string? Error)> RemoveTimeoutAsync(ulong guildId, ulong userId, string auditReason, CancellationToken cancellationToken) =>
            Task.FromResult((true, (string?)null));

        public Task<(ulong MessageId, string? Error)> SendPublicityAsync(ulong channelId, PublicityPayload payload, CancellationToken cancellationToken)
        {
            if (!PublicityShouldSucceed)
            {
                return Task.FromResult((0UL, (string?)"500 公示频道发送失败"));
            }

            PublicityPayloads.Add(payload);
            return Task.FromResult((777001UL, (string?)null));
        }

        public Task<(ulong MessageId, string? Error)> SendCardAsync(ulong channelId, MessageComponent card, CancellationToken cancellationToken) =>
            Task.FromResult((888001UL, (string?)null));

        public Task<bool> EditCardAsync(ulong channelId, ulong messageId, MessageComponent card, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<ulong> FetchThreadOwnerIdAsync(ulong threadId, CancellationToken cancellationToken) =>
            Task.FromResult(0UL);
    }
}
