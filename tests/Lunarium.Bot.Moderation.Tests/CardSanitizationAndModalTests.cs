using Discord;
using Lunarium.Bot.Moderation.Component;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class CardSanitizationAndModalTests
{
    [Fact]
    public void BuildDmReminderCard_UsesTieredColorsHeadingsAndNeutralUserDescriptions()
    {
        var tier1 = ModerationCardBuilder.BuildDmReminderCard(new DmReminderPayload(
            GuildId: 10001,
            UserId: 1,
            AppliedTier: 1,
            PrimaryRule: ModerationRuleKind.NonOpSingleThreadFreq,
            Reason: ModerationRuleKind.NonOpSingleThreadFreq.DescribeForUserNotice(),
            ThreadPenaltySummary: null,
            NextEscalationHint: PunishmentTierTable.GetSpec(1).NextEscalationHint,
            CleanResetDays: 7));
        var tier1Container = Assert.IsType<ContainerComponent>(Assert.Single(tier1.Components));
        Assert.Equal(new Color(0x58B9FF), tier1Container.AccentColor);
        var tier1Text = CollectAllTextDisplays(tier1);
        Assert.Contains("### 💬 论坛互动节奏小提示", tier1Text);
        Assert.Contains("单帖高频顶帖", tier1Text);
        Assert.Contains("不影响正常发言", tier1Text);

        var tier2 = ModerationCardBuilder.BuildDmReminderCard(new DmReminderPayload(
            GuildId: 10001,
            UserId: 1,
            AppliedTier: 2,
            PrimaryRule: ModerationRuleKind.OpOldMultiThreadRhythm,
            Reason: ModerationRuleKind.OpOldMultiThreadRhythm.DescribeForUserNotice(),
            ThreadPenaltySummary: null,
            NextEscalationHint: PunishmentTierTable.GetSpec(2).NextEscalationHint,
            CleanResetDays: 7));
        var tier2Container = Assert.IsType<ContainerComponent>(Assert.Single(tier2.Components));
        Assert.Equal(Color.Teal, tier2Container.AccentColor);
        var tier2Text = CollectAllTextDisplays(tier2);
        Assert.Contains("### 💬 论坛互动节奏提醒", tier2Text);
        Assert.Contains("多篇老帖集中捞帖", tier2Text);
        Assert.Contains("此前的提醒记录都会自动清零", tier2Text);

        var tier3 = ModerationCardBuilder.BuildDmReminderCard(new DmReminderPayload(
            GuildId: 10001,
            UserId: 1,
            AppliedTier: 3,
            PrimaryRule: ModerationRuleKind.ScriptPatternSuspected,
            Reason: ModerationRuleKind.ScriptPatternSuspected.DescribeForUserNotice(),
            ThreadPenaltySummary: null,
            NextEscalationHint: PunishmentTierTable.GetSpec(3).NextEscalationHint,
            CleanResetDays: 7));
        var tier3Container = Assert.IsType<ContainerComponent>(Assert.Single(tier3.Components));
        Assert.Equal(Color.Gold, tier3Container.AccentColor);
        var tier3Text = CollectAllTextDisplays(tier3);
        Assert.Contains("### 📌 论坛互动节奏提醒（第 3 次）", tier3Text);
        Assert.Contains("最后一次温和提醒", tier3Text);
        Assert.Contains("累计提醒记录就会自动清零", tier3Text);

        foreach (var kind in Enum.GetValues<ModerationRuleKind>())
        {
            var title = kind.DescribeForUserTitle();
            var notice = kind.DescribeForUserNotice();
            Assert.False(string.IsNullOrWhiteSpace(title));
            Assert.False(string.IsNullOrWhiteSpace(notice));
            Assert.DoesNotContain("A/B", notice, StringComparison.Ordinal);
            Assert.DoesNotContain("保护底线", notice, StringComparison.Ordinal);
            Assert.DoesNotContain("纯水", notice, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PublicityCard_NeverLeaksStaffId_CaseId_OrThreadLinks()
    {
        var payload = new PublicityPayload(
            GuildId: 10001,
            UserId: 424242,
            PrimaryRule: ModerationRuleKind.OpOldMultiThreadRhythm,
            EffectiveTier: 5,
            ActiveStreakCount: 5,
            TimeoutMinutes: 360,
            ThreadAction: ThreadEnforcementAction.PriorityArchive,
            AffectedThreadCount: 3,
            ThreadDurationMinutes: 1440,
            NextEscalationHint: "下次违规将禁言 12 小时",
            CleanResetDays: 7);

        var component = ModerationCardBuilder.BuildPublicityCard(payload);
        var rendered = CollectAllTextDisplays(component);

        Assert.Contains("<@424242>", rendered);
        Assert.Contains("老帖多作品集中超频捞帖", rendered);
        Assert.Contains("禁言 6 小时", rendered);
        Assert.Contains("涉事帖子（3 个）已优先归档 1 天", rendered);

        // 严格脱敏断言：无帖子链接、无内部单号、无操作人/管理员字样
        Assert.DoesNotContain("<#", rendered);
        Assert.DoesNotContain("Mod-", rendered);
        Assert.DoesNotContain("操作人", rendered);
        Assert.DoesNotContain("审批人", rendered);
        Assert.DoesNotContain("管理员", rendered);
        Assert.Empty(CollectButtons(component));
    }

    [Fact]
    public void DmAndPublicityCards_RenderAppealChannelLinkAndButton_OnlyWhenConfigured()
    {
        const ulong guildId = 1291925535324110879UL;
        const ulong appealChannelId = 1374608096076500992UL;
        var expectedUrl = $"https://discord.com/channels/{guildId}/{appealChannelId}";

        // 未配置时保持兜底且不生成链接按钮
        var dmDefault = ModerationCardBuilder.BuildDmReminderCard(new DmReminderPayload(
            GuildId: guildId,
            UserId: 777,
            AppliedTier: 1,
            PrimaryRule: ModerationRuleKind.OpNewThreadFreq,
            Reason: ModerationRuleKind.OpNewThreadFreq.DescribeForUserNotice(),
            ThreadPenaltySummary: null,
            NextEscalationHint: PunishmentTierTable.GetSpec(1).NextEscalationHint,
            CleanResetDays: 7));
        Assert.Contains("欢迎随时通过社区工单联系管理核实", CollectAllTextDisplays(dmDefault));
        Assert.Empty(CollectButtons(dmDefault));

        // 已配置时 DM 与公示卡均渲染 <#{appealChannelId}> 与 Link 按钮
        var dmWithAppeal = ModerationCardBuilder.BuildDmReminderCard(new DmReminderPayload(
            GuildId: guildId,
            UserId: 777,
            AppliedTier: 1,
            PrimaryRule: ModerationRuleKind.OpNewThreadFreq,
            Reason: ModerationRuleKind.OpNewThreadFreq.DescribeForUserNotice(),
            ThreadPenaltySummary: null,
            NextEscalationHint: PunishmentTierTable.GetSpec(1).NextEscalationHint,
            CleanResetDays: 7,
            AppealChannelId: appealChannelId));
        var dmText = CollectAllTextDisplays(dmWithAppeal);
        Assert.Contains($"随时可以点下方按钮前往 <#{appealChannelId}> 联系管理，我们会尽快核实。", dmText);
        var dmBtn = Assert.Single(CollectButtons(dmWithAppeal));
        Assert.Equal(ButtonStyle.Link, dmBtn.Style);
        Assert.Equal("联系管理", dmBtn.Label);
        Assert.Equal(expectedUrl, dmBtn.Url);

        var pubWithAppeal = ModerationCardBuilder.BuildPublicityCard(new PublicityPayload(
            GuildId: guildId,
            UserId: 424242,
            PrimaryRule: ModerationRuleKind.OpOldMultiThreadRhythm,
            EffectiveTier: 5,
            ActiveStreakCount: 5,
            TimeoutMinutes: 360,
            ThreadAction: ThreadEnforcementAction.PriorityArchive,
            AffectedThreadCount: 3,
            ThreadDurationMinutes: 1440,
            NextEscalationHint: "下次违规将禁言 12 小时",
            CleanResetDays: 7,
            AppealChannelId: appealChannelId));
        var pubText = CollectAllTextDisplays(pubWithAppeal);
        Assert.Contains($"如果对该结果有异议，请前往 <#{appealChannelId}> 联系管理。", pubText);
        Assert.DoesNotContain("Mod-", pubText);
        Assert.DoesNotContain("操作人", pubText);
        Assert.DoesNotContain("审批人", pubText);
        Assert.DoesNotContain("管理员", pubText);
        var pubBtn = Assert.Single(CollectButtons(pubWithAppeal));
        Assert.Equal(ButtonStyle.Link, pubBtn.Style);
        Assert.Equal("联系管理", pubBtn.Label);
        Assert.Equal(expectedUrl, pubBtn.Url);
    }

    [Fact]
    public void ReviewAndAuditCards_BuildCleanlyAcrossAllLifecycleStates()
    {
        var now = DateTimeOffset.UtcNow;
        var modCase = new ModerationCase
        {
            CaseId = 12,
            GuildId = 10001,
            TargetUserId = 777,
            TargetDisplayName = "TestUser",
            IsOpViolation = true,
            Source = ModerationCaseSource.AutoDetected,
            Status = ModerationCaseStatus.PendingReview,
            CreatedAt = now.AddMinutes(-10),
            LastUpdatedAt = now,
            TriggeredRules = [ModerationRuleKind.ScriptPatternSuspected],
            TriggerSummary = "24 小时内命中疑似自动秒删脚本",
            InvolvedThreadIds = [5001, 5002],
            EvidenceSnapshots =
            [
                new EvidenceSnapshot
                {
                    MessageId = 6001,
                    ThreadId = 5001,
                    AuthorId = 777,
                    AuthorDisplayName = "TestUser",
                    CreatedAt = now.AddMinutes(-8),
                    Content = ".",
                    DeletedAt = now.AddMinutes(-8).AddSeconds(4),
                    LifeSeconds = 4,
                    DeleteActorKind = DeleteActorKind.Self,
                },
            ],
            Triage = new TriageSnapshot
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.High,
                Summary = "OP 连续秒删短字符顶帖",
                AntiEvasionSuspected = true,
                ScriptSuspected = true,
                AntiEvasionNote = "刻意发句号后 4 秒内删除",
                TurnsUsed = 2,
                ToolTraceSummary = "T1:get_thread_context(ok) → T1:get_user_recent_messages(ok)",
                TokenSummary = "in=500(cache=400), out=90, think=30",
                CompletedAt = now,
            },
            Execution = new CaseExecutionState
            {
                AppliedTier = 8,
                ApplyOpThreadPenalty = true,
                EffectiveReason = "疑似脚本顶帖跳级",
                UserStep = new UserExecutionStep
                {
                    IsReminderOnly = false,
                    TimeoutMinutes = 1440,
                    Status = ExecutionStepStatus.Succeeded,
                    Detail = "已禁言 1 天",
                },
                ThreadSteps =
                [
                    new ThreadExecutionStep
                    {
                        ThreadId = 5001,
                        Action = ThreadEnforcementAction.ThreadLock,
                        DurationMinutes = 72 * 60,
                        SequenceId = "mod-12-t-5001",
                        Status = ExecutionStepStatus.Succeeded,
                        Detail = "已归档并锁帖（3 天）",
                    },
                    new ThreadExecutionStep
                    {
                        ThreadId = 5002,
                        Action = ThreadEnforcementAction.ThreadLock,
                        DurationMinutes = 72 * 60,
                        SequenceId = "mod-12-t-5002",
                        Status = ExecutionStepStatus.Failed,
                        Detail = "Archive RPC 失败（HTTP 500）",
                    },
                ],
                LedgerRecordId = 7,
            },
            OperationLogs =
            [
                new CaseOperationLog
                {
                    Timestamp = now,
                    ActorId = 9001,
                    Action = "审批执行",
                    Detail = "按第 6 档开始执行",
                },
            ],
        };

        var userStatus = new UserViolationStatus
        {
            ActiveStreakCount = 7,
            RecommendedTier = 8,
            ActiveRecords = [],
            RecentRecords = [],
        };

        foreach (var status in Enum.GetValues<ModerationCaseStatus>())
        {
            modCase.Status = status;
            var card = ModerationCardBuilder.BuildReviewCard(modCase, userStatus);
            Assert.NotNull(card);
        }

        // 第 8 档应展示人工复核提示，脚本规则应展示强制人工复核提示
        modCase.Status = ModerationCaseStatus.Executed;
        var tier8Text = CollectAllTextDisplays(ModerationCardBuilder.BuildReviewCard(modCase, userStatus));
        Assert.Contains("第 8 档人工复核提醒", tier8Text);
        Assert.Contains("疑似脚本顶帖（强制人工复核", tier8Text);

        // OP 在第 1~3 档提醒期间，待审卡片不得出现「涉事帖 不处理」
        var opTier1Case = new ModerationCase
        {
            CaseId = 13,
            GuildId = 10001,
            TargetUserId = 778,
            TargetDisplayName = "OpUser",
            IsOpViolation = true,
            Source = ModerationCaseSource.AutoDetected,
            Status = ModerationCaseStatus.PendingReview,
            CreatedAt = now,
            LastUpdatedAt = now,
            TriggeredRules = [ModerationRuleKind.OpNewThreadFreq],
            TriggerSummary = "新帖单帖超频",
            InvolvedThreadIds = [5001],
        };
        var opTier1Text = CollectAllTextDisplays(ModerationCardBuilder.BuildReviewCard(opTier1Case, new UserViolationStatus
        {
            ActiveStreakCount = 0,
            RecommendedTier = 1,
            ActiveRecords = [],
            RecentRecords = [],
        }));
        Assert.DoesNotContain("不处理", opTier1Text);

        Assert.NotNull(ModerationCardBuilder.BuildAiDismissedLogCard(modCase));
        Assert.NotNull(ModerationCardBuilder.BuildAuditStatusCard(modCase));
        Assert.NotNull(ModerationCardBuilder.BuildEvidenceDetailCard(modCase));

        var dmCard = ModerationCardBuilder.BuildDmReminderCard(new DmReminderPayload(
            GuildId: 10001,
            UserId: 777,
            AppliedTier: 2,
            PrimaryRule: ModerationRuleKind.NonOpCrossThreadSweep,
            Reason: ModerationRuleKind.NonOpCrossThreadSweep.DescribeForUserNotice(),
            ThreadPenaltySummary: null,
            NextEscalationHint: PunishmentTierTable.GetSpec(2).NextEscalationHint,
            CleanResetDays: 7));
        var dmText = CollectAllTextDisplays(dmCard);
        Assert.Contains("第 2 / 3 次提醒", dmText);
        Assert.Contains("多帖连续简短回复", dmText);
        Assert.DoesNotContain("嫌疑人", dmText);
        Assert.DoesNotContain("纯水", dmText);

        var queryStatus = new UserViolationStatus
        {
            ActiveStreakCount = 4,
            RecommendedTier = 5,
            ActiveRecords = [],
            RecentRecords =
            [
                new ViolationRecord
                {
                    RecordId = 2,
                    EffectiveTier = 5,
                    TimeoutMinutes = null,
                    Reason = "高档未禁言记录",
                    ExecutedAt = now,
                },
                new ViolationRecord
                {
                    RecordId = 1,
                    EffectiveTier = 3,
                    TimeoutMinutes = null,
                    Reason = "第3档提醒记录",
                    ExecutedAt = now.AddMinutes(-5),
                },
            ],
        };
        var queryText = CollectAllTextDisplays(ModerationCardBuilder.BuildUserQueryCard("TestGuild", 777, queryStatus, 7));
        Assert.Contains("第5档 (未禁言)", queryText);
        Assert.Contains("第3档 (仅提醒)", queryText);

        var modal = ModerationModalBuilder.BuildCustomExecutionModal(modCase, 8);
        Assert.Equal("mod:custom_submit:12", modal.CustomId);
        var tierInput = modal.Component.Components
            .OfType<LabelComponent>()
            .Select(l => l.Component)
            .OfType<TextInputComponent>()
            .SingleOrDefault(c => c.CustomId == "tier")
            ?? modal.Component.Components
                .OfType<ActionRowComponent>()
                .SelectMany(r => r.Components)
                .OfType<TextInputComponent>()
                .Single(c => c.CustomId == "tier");
        Assert.Equal("8", tierInput.Value);
    }

    [Fact]
    public void ReviewCard_IsCompact_SanitizesCustomEmoji_HidesToolTrace_AndMovesDetailsToEvidenceCard()
    {
        var now = DateTimeOffset.UtcNow;
        var threads = Enumerable.Range(0, 16).Select(i => 5001UL + (ulong)i).ToList();
        var modCase = new ModerationCase
        {
            CaseId = 44,
            GuildId = 10001,
            TargetUserId = 777,
            TargetDisplayName = "TestUser",
            IsOpViolation = false,
            Source = ModerationCaseSource.AutoDetected,
            Status = ModerationCaseStatus.PendingReview,
            CreatedAt = now.AddMinutes(-10),
            LastUpdatedAt = now,
            TriggeredRules = [ModerationRuleKind.NonOpCrossThreadSweep],
            TriggerSummary = "非 OP 违规：10 分钟内跨 9 个不同帖子发送低信息量消息",
            InvolvedThreadIds = threads,
            EvidenceSnapshots = Enumerable.Range(0, 5).Select(i => new EvidenceSnapshot
            {
                MessageId = 6001UL + (ulong)i,
                ThreadId = threads[i],
                AuthorId = 777,
                AuthorDisplayName = "TestUser",
                CreatedAt = now.AddMinutes(-5 + i),
                Content = "<:Boost:1395280132754636841> 测试消息内容 " + new string('长', 120),
            }).ToList(),
            Triage = new TriageSnapshot
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.Medium,
                Summary = "**【轻度取卡扫楼】**\n- 70 秒内跨 4 帖发送低信息量回复\n- 无互顶与秒删迹象",
                TurnsUsed = 3,
                ToolTraceSummary = "T1:get_thread_context(ok) → T2:get_user_recent_messages(ok)",
                TokenSummary = "in=500(cache=400), out=90, think=30",
                CompletedAt = now,
            },
            OperationLogs = Enumerable.Range(0, 5).Select(i => new CaseOperationLog
            {
                Timestamp = now.AddMinutes(-5 + i),
                ActorId = 0,
                Action = "合并新触发证据",
                Detail = $"新增 1 条证据，涉事帖子累计 {11 + i} 个",
            }).ToList(),
        };

        var reviewText = CollectAllTextDisplays(ModerationCardBuilder.BuildReviewCard(modCase, new UserViolationStatus
        {
            ActiveStreakCount = 0,
            RecommendedTier = 1,
            ActiveRecords = [],
            RecentRecords = [],
        }));

        // 主卡最多展示 3 个帖子提及；自定义表情被安全转成 :name:，不再出现截断标签；工具轨迹不出现在主卡
        Assert.True(System.Text.RegularExpressions.Regex.Matches(reviewText, "<#").Count <= 3);
        Assert.DoesNotContain("调查轨迹", reviewText, StringComparison.Ordinal);
        Assert.DoesNotContain("get_thread_context", reviewText, StringComparison.Ordinal);
        Assert.DoesNotContain("<:Boost:", reviewText, StringComparison.Ordinal);
        Assert.Contains(":Boost:", reviewText, StringComparison.Ordinal);
        Assert.Contains("还有 2 条证据", reviewText, StringComparison.Ordinal);
        Assert.Contains("**【轻度取卡扫楼】**\n- 70 秒内跨 4 帖发送低信息量回复\n- 无互顶与秒删迹象", reviewText, StringComparison.Ordinal);

        // 连续合并日志折叠显示，不再重复刷 5 行
        Assert.Contains("合并新触发证据 ×5", reviewText, StringComparison.Ordinal);
        Assert.Equal(1, CountLinesContaining(reviewText, "合并新触发证据"));

        var evidenceText = CollectAllTextDisplays(ModerationCardBuilder.BuildEvidenceDetailCard(modCase));
        Assert.Contains("AI 调查轨迹", evidenceText, StringComparison.Ordinal);
        Assert.Contains("get_thread_context", evidenceText, StringComparison.Ordinal);
        Assert.Contains("操作记录（共 5 条）", evidenceText, StringComparison.Ordinal);
        Assert.Contains("#5016", evidenceText, StringComparison.Ordinal);

        modCase.Status = ModerationCaseStatus.DismissedByAi;
        var dismissedText = CollectAllTextDisplays(ModerationCardBuilder.BuildAiDismissedLogCard(modCase));
        Assert.DoesNotContain("调查轨迹", dismissedText, StringComparison.Ordinal);
        Assert.Contains("⚪ AI 预审：无需人工审批（仅留档）", dismissedText, StringComparison.Ordinal);
        Assert.Contains("> 判定为正常互动/误报，未生成待审单", dismissedText, StringComparison.Ordinal);
        Assert.Contains("### 🤖 判定依据 · 置信度 Medium", dismissedText, StringComparison.Ordinal);
        Assert.True(System.Text.RegularExpressions.Regex.Matches(dismissedText, "<#").Count <= 3);

        var statusText = CollectAllTextDisplays(ModerationCardBuilder.BuildAuditStatusCard(modCase));
        Assert.True(System.Text.RegularExpressions.Regex.Matches(statusText, "<#").Count <= 3);
        var dismissedStatusText = CollectAllTextDisplays(ModerationCardBuilder.BuildAuditStatusCard(modCase));
        Assert.Contains("⚪ 无需人工审批（AI 已留档）", dismissedStatusText, StringComparison.Ordinal);

        modCase.Status = ModerationCaseStatus.Executed;
        modCase.Execution = new CaseExecutionState
        {
            AppliedTier = 1,
            ApplyOpThreadPenalty = true,
            AutoExecuted = true,
            EffectiveReason = "首次违规自动执行",
            LedgerRecordId = 7,
        };
        var autoExecutedText = CollectAllTextDisplays(ModerationCardBuilder.BuildReviewCard(modCase, new UserViolationStatus
        {
            ActiveStreakCount = 1,
            RecommendedTier = 2,
            ActiveRecords = [],
            RecentRecords = [],
        }));
        Assert.Contains("系统自动提醒（第 1 档）", autoExecutedText, StringComparison.Ordinal);
        Assert.Contains("/风控 撤销 V-00007", autoExecutedText, StringComparison.Ordinal);

        modCase.Triage = new TriageSnapshot
        {
            Decision = TriageDecision.Escalate,
            Confidence = TriageConfidence.Medium,
            Summary = "**【非OP单帖超频】**\n- 3:0 一致提醒",
            CompletedAt = now,
            Council = new CouncilTranscript
            {
                Debated = false,
                FinalEscalateCount = 3,
                FinalDismissCount = 0,
                Members =
                [
                    new CouncilMemberOpinion { Role = "KANT-1", Vote = TriageDecision.Escalate, Confidence = TriageConfidence.Medium, OneLiner = "K" },
                    new CouncilMemberOpinion { Role = "MILL-2", Vote = TriageDecision.Escalate, Confidence = TriageConfidence.Medium, OneLiner = "M" },
                    new CouncilMemberOpinion { Role = "ARISTOTLE-3", Vote = TriageDecision.Escalate, Confidence = TriageConfidence.Medium, OneLiner = "A" },
                ],
            },
        };
        var magiAutoReviewText = CollectAllTextDisplays(ModerationCardBuilder.BuildReviewCard(modCase, new UserViolationStatus
        {
            ActiveStreakCount = 1,
            RecommendedTier = 2,
            ActiveRecords = [],
            RecentRecords = [],
        }));
        Assert.Contains("MAGI 3:0 · Medium", magiAutoReviewText, StringComparison.Ordinal);
        Assert.DoesNotContain("AI High 置信度", magiAutoReviewText, StringComparison.Ordinal);

        var magiAutoStatusText = CollectAllTextDisplays(ModerationCardBuilder.BuildAuditStatusCard(modCase));
        Assert.Contains("MAGI 3:0 · Medium", magiAutoStatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("AI High 置信度", magiAutoStatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewCard_PendingTimeoutHint_AndExpiredStatus_RenderExpectedCopyAndReadOnlyButtons()
    {
        var start = new DateTimeOffset(2026, 12, 30, 1, 0, 0, TimeSpan.Zero);
        var modCase = new ModerationCase
        {
            CaseId = 42,
            GuildId = 10001UL,
            TargetUserId = 20002UL,
            TargetDisplayName = "测试用户",
            Source = ModerationCaseSource.AutoDetected,
            Status = ModerationCaseStatus.PendingReview,
            CreatedAt = start,
            LastUpdatedAt = start,
            PendingReviewSince = start,
            TriggeredRules = [ModerationRuleKind.OpOldThreadCooldown],
            TriggerSummary = "老帖冷却触发",
            InvolvedThreadIds = [30001UL],
            Triage = new TriageSnapshot
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.Medium,
                Summary = "待审测试",
                CompletedAt = start,
                Council = new CouncilTranscript
                {
                    Debated = false,
                    FinalEscalateCount = 2,
                    FinalDismissCount = 1,
                    Members =
                    [
                        new CouncilMemberOpinion { Role = "KANT-1", Vote = TriageDecision.Escalate, Confidence = TriageConfidence.Medium, OneLiner = "K" },
                        new CouncilMemberOpinion { Role = "MILL-2", Vote = TriageDecision.Dismiss, Confidence = TriageConfidence.Medium, OneLiner = "M" },
                        new CouncilMemberOpinion { Role = "ARISTOTLE-3", Vote = TriageDecision.Escalate, Confidence = TriageConfidence.Medium, OneLiner = "A" },
                    ],
                },
            },
        };

        var expectedDeadline = start.AddMinutes(240).ToUnixTimeSeconds();
        var pendingWithTimeout = CollectAllTextDisplays(ModerationCardBuilder.BuildReviewCard(modCase, null, reviewTimeoutMinutes: 240));
        Assert.Contains($"将于 <t:{expectedDeadline}:R> 超时关闭", pendingWithTimeout, StringComparison.Ordinal);

        var pendingNoTimeout = CollectAllTextDisplays(ModerationCardBuilder.BuildReviewCard(modCase, null, reviewTimeoutMinutes: 0));
        Assert.DoesNotContain("超时关闭", pendingNoTimeout, StringComparison.Ordinal);

        modCase.Status = ModerationCaseStatus.Expired;
        var expiredReview = ModerationCardBuilder.BuildReviewCard(modCase, null, reviewTimeoutMinutes: 240);
        var expiredReviewText = CollectAllTextDisplays(expiredReview);
        Assert.Contains("⌛ 已超时自动关闭", expiredReviewText, StringComparison.Ordinal);
        Assert.DoesNotContain("超时关闭 |", expiredReviewText, StringComparison.Ordinal);
        Assert.DoesNotContain($"将于 <t:{expectedDeadline}:R>", expiredReviewText, StringComparison.Ordinal);

        var buttonIds = CollectButtons(expiredReview).Select(b => b.CustomId).ToList();
        Assert.Equal(2, buttonIds.Count);
        Assert.Contains(buttonIds, id => id.StartsWith("mod:evidence:", StringComparison.Ordinal));
        Assert.Contains(buttonIds, id => id.StartsWith("mod:council:", StringComparison.Ordinal));
        Assert.DoesNotContain(buttonIds, id => id.StartsWith("mod:approve:", StringComparison.Ordinal));
        Assert.DoesNotContain(buttonIds, id => id.StartsWith("mod:custom:", StringComparison.Ordinal));
        Assert.DoesNotContain(buttonIds, id => id.StartsWith("mod:dismiss:", StringComparison.Ordinal));
        Assert.DoesNotContain(buttonIds, id => id.StartsWith("mod:reopen:", StringComparison.Ordinal));

        var expiredStatusText = CollectAllTextDisplays(ModerationCardBuilder.BuildAuditStatusCard(modCase));
        Assert.Contains("⌛ 已超时自动关闭", expiredStatusText, StringComparison.Ordinal);
    }

    private static int CountLinesContaining(string text, string value) =>
        text.Split('\n').Count(line => line.Contains(value, StringComparison.Ordinal));

    private static string CollectAllTextDisplays(MessageComponent component)
    {
        var texts = new List<string>();
        Walk(component.Components, texts);
        return string.Join("\n", texts);
    }

    private static void Walk(IEnumerable<IMessageComponent> components, List<string> sink)
    {
        foreach (var item in components)
        {
            switch (item)
            {
                case TextDisplayComponent td:
                    sink.Add(td.Content);
                    break;
                case ContainerComponent container:
                    Walk(container.Components, sink);
                    break;
                case SectionComponent section:
                    Walk(section.Components, sink);
                    break;
            }
        }
    }

    private static List<ButtonComponent> CollectButtons(MessageComponent component)
    {
        var buttons = new List<ButtonComponent>();
        WalkButtons(component.Components, buttons);
        return buttons;
    }

    private static void WalkButtons(IEnumerable<IMessageComponent> components, List<ButtonComponent> sink)
    {
        foreach (var item in components)
        {
            switch (item)
            {
                case ButtonComponent button:
                    sink.Add(button);
                    break;
                case ContainerComponent container:
                    WalkButtons(container.Components, sink);
                    break;
                case ActionRowComponent row:
                    WalkButtons(row.Components, sink);
                    break;
            }
        }
    }
}
