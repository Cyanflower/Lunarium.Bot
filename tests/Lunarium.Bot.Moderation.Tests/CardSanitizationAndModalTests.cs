using Discord;
using Lunarium.Bot.Moderation.Component;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class CardSanitizationAndModalTests
{
    [Fact]
    public void PublicityCard_NeverLeaksStaffId_CaseId_OrThreadLinks()
    {
        var payload = new PublicityPayload(
            GuildId: 10001,
            UserId: 424242,
            PrimaryRule: ModerationRuleKind.OpHighFreqSelfBump,
            EffectiveTier: 3,
            ActiveStreakCount: 3,
            TimeoutMinutes: 360,
            ThreadAction: ThreadEnforcementAction.PriorityArchive,
            AffectedThreadCount: 3,
            ThreadDurationMinutes: 1440,
            NextEscalationHint: "下次违规将禁言 12 小时",
            CleanResetDays: 7);

        var component = ModerationCardBuilder.BuildPublicityCard(payload);
        var rendered = CollectAllTextDisplays(component);

        Assert.Contains("<@424242>", rendered);
        Assert.Contains("高频恶意自顶", rendered);
        Assert.Contains("禁言 6 小时", rendered);
        Assert.Contains("涉事帖子（3 个）已优先归档 1 天", rendered);

        // 严格脱敏断言：无帖子链接、无内部单号、无操作人/管理员字样
        Assert.DoesNotContain("<#", rendered);
        Assert.DoesNotContain("Mod-", rendered);
        Assert.DoesNotContain("操作人", rendered);
        Assert.DoesNotContain("审批人", rendered);
        Assert.DoesNotContain("管理员", rendered);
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
            TriggeredRules = [ModerationRuleKind.OpGhostBump],
            TriggerSummary = "24 小时内触发 2 次幽灵顶帖",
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
                AntiEvasionNote = "刻意发句号后 4 秒内删除",
                TurnsUsed = 2,
                ToolTraceSummary = "T1:get_thread_context(ok) → T1:get_user_recent_messages(ok)",
                TokenSummary = "in=500(cache=400), out=90, think=30",
                CompletedAt = now,
            },
            Execution = new CaseExecutionState
            {
                AppliedTier = 6,
                ApplyOpThreadPenalty = true,
                EffectiveReason = "多次幽灵顶帖",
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
            ActiveStreakCount = 5,
            RecommendedTier = 6,
            ActiveRecords = [],
            RecentRecords = [],
        };

        foreach (var status in Enum.GetValues<ModerationCaseStatus>())
        {
            modCase.Status = status;
            var card = ModerationCardBuilder.BuildReviewCard(modCase, userStatus);
            Assert.NotNull(card);
        }

        Assert.NotNull(ModerationCardBuilder.BuildAiDismissedLogCard(modCase));
        Assert.NotNull(ModerationCardBuilder.BuildAuditStatusCard(modCase));
        Assert.NotNull(ModerationCardBuilder.BuildEvidenceDetailCard(modCase));

        var dmCard = ModerationCardBuilder.BuildDmReminderCard(new DmReminderPayload(
            GuildId: 10001,
            UserId: 777,
            PrimaryRule: ModerationRuleKind.NonOpCrossThreadSweep,
            Reason: "短时间内在多个不同帖子连续发送低信息量回复",
            ThreadPenaltySummary: null,
            NextEscalationHint: "下次违规将禁言 1 小时",
            CleanResetDays: 7));
        var dmText = CollectAllTextDisplays(dmCard);
        Assert.Contains("第 1 档", dmText);
        Assert.DoesNotContain("嫌疑人", dmText);

        var queryStatus = new UserViolationStatus
        {
            ActiveStreakCount = 2,
            RecommendedTier = 3,
            ActiveRecords = [],
            RecentRecords =
            [
                new ViolationRecord
                {
                    RecordId = 2,
                    EffectiveTier = 3,
                    TimeoutMinutes = null,
                    Reason = "高档未禁言记录",
                    ExecutedAt = now,
                },
                new ViolationRecord
                {
                    RecordId = 1,
                    EffectiveTier = 1,
                    TimeoutMinutes = null,
                    Reason = "第1档提醒记录",
                    ExecutedAt = now.AddMinutes(-5),
                },
            ],
        };
        var queryText = CollectAllTextDisplays(ModerationCardBuilder.BuildUserQueryCard("TestGuild", 777, queryStatus, 7));
        Assert.Contains("第3档 (未禁言)", queryText);
        Assert.Contains("第1档 (仅提醒)", queryText);

        var modal = ModerationModalBuilder.BuildCustomExecutionModal(modCase, 6);
        Assert.Equal("mod:custom_submit:12", modal.CustomId);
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
        Assert.Contains("系统自动执行第 1 档", autoExecutedText, StringComparison.Ordinal);
        Assert.Contains("/风控 撤销 V-00007", autoExecutedText, StringComparison.Ordinal);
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
}
