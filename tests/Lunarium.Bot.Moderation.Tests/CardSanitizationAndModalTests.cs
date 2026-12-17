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
