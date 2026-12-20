using System.Net;
using System.Text.Json.Serialization.Metadata;
using Discord;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Bot.Proto.Archive;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class WorkflowStateMachineTests
{
    private const ulong GuildId = 10001;
    private const ulong ForumId = 20001;
    private const ulong ReviewChannelId = 30001;
    private const ulong AuditLogChannelId = 30002;
    private const ulong PublicityChannelId = 30003;

    [Fact]
    public async Task EscalateThenRepeatedTrigger_MergesIntoExistingPendingCaseWithoutSecondAiCall()
    {
        var dir = CreateTempDir();
        try
        {
            var aiCalls = 0;
            await using var h = CreateWorkflowHarness(dir, (_, _) =>
            {
                aiCalls++;
                return Task.FromResult(new TriageVerdict
                {
                    Decision = TriageDecision.Escalate,
                    Confidence = TriageConfidence.High,
                    Summary = "跨贴扫楼确认需审批",
                });
            });

            var t0 = DateTimeOffset.UtcNow;
            SeedCachedMessage(h.Cache, threadId: 5001, msgId: 6001, userId: 42, ownerId: 999, content: "顶", t0);
            SeedCachedMessage(h.Cache, threadId: 5002, msgId: 6002, userId: 42, ownerId: 999, content: "dd", t0.AddSeconds(10));

            // 第 1 次触发 -> 调 AI -> 创建 PendingReview，并在审批频道 + 日志频道各发 1 张卡
            var accepted1 = await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(42, isOp: false, ModerationRuleKind.NonOpCrossThreadSweep, [5001], [6001], t0),
                CancellationToken.None);
            Assert.True(accepted1);
            Assert.Equal(1, aiCalls);
            Assert.Equal(1, h.Gateway.SentCards.Count(c => c.ChannelId == ReviewChannelId));
            Assert.Equal(1, h.Gateway.SentCards.Count(c => c.ChannelId == AuditLogChannelId));

            var pending = h.CaseStore.FindPendingCase(GuildId, 42);
            Assert.NotNull(pending);
            Assert.Equal(ModerationCaseStatus.PendingReview, pending.Status);
            Assert.Single(pending.InvolvedThreadIds);

            // 第 2 次同用户触发 -> 直接原地合并进已有 Pending 单据，不重调 AI、不新发卡、仅原地 Edit 刷新
            var accepted2 = await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(42, isOp: false, ModerationRuleKind.NonOpSameThreadRepeat, [5002], [6002], t0.AddSeconds(15)),
                CancellationToken.None);
            Assert.True(accepted2);
            Assert.Equal(1, aiCalls); // 未重调 AI
            Assert.Equal(1, h.Gateway.SentCards.Count(c => c.ChannelId == ReviewChannelId)); // 未刷屏发新卡
            Assert.Contains(h.Gateway.EditedCards, e => e.ChannelId == ReviewChannelId && e.MessageId == pending.ReviewMessageId);
            Assert.Contains(h.Gateway.EditedCards, e => e.ChannelId == AuditLogChannelId && e.MessageId == pending.AuditLogMessageId);

            var merged = h.CaseStore.GetCase(pending.CaseId)!;
            Assert.Equal(2, merged.InvolvedThreadIds.Count);
            Assert.Equal(2, merged.TriggeredRules.Count);
            Assert.Equal(2, merged.EvidenceSnapshots.Count);
            Assert.Contains("跨贴连续扫楼", merged.TriggerSummary);
            Assert.Contains("同贴连续重复刷屏", merged.TriggerSummary);
            Assert.Contains(merged.OperationLogs, l => l.Action == "合并新触发证据");

            // 第 3 次仍命中同一规则：摘要不重复拼接，证据合并日志在落盘时折叠为一条并累计次数
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(42, isOp: false, ModerationRuleKind.NonOpSameThreadRepeat, [5002], [6002], t0.AddSeconds(20)),
                CancellationToken.None));
            var mergedAgain = h.CaseStore.GetCase(pending.CaseId)!;
            Assert.Equal(1, CountOccurrences(mergedAgain.TriggerSummary, "同贴连续重复刷屏"));
            Assert.Equal(2, mergedAgain.TriggerSummaries.Count);
            var mergeLog = Assert.Single(mergedAgain.OperationLogs, l => l.Action == "合并新触发证据");
            Assert.Equal(2, mergeLog.RepeatCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task AiDismiss_Enforces10MinCooldown_BreaksOnDifferentRule_AndAllowsStaffReopenThenDismiss()
    {
        var dir = CreateTempDir();
        try
        {
            var aiCalls = 0;
            await using var h = CreateWorkflowHarness(dir, (_, _) =>
            {
                aiCalls++;
                return Task.FromResult(new TriageVerdict
                {
                    Decision = TriageDecision.Dismiss,
                    Confidence = TriageConfidence.High,
                    Summary = "正常互动放行",
                });
            });

            var t0 = DateTimeOffset.UtcNow;
            SeedCachedMessage(h.Cache, 5001, 6001, 77, 999, "哈哈", t0);

            // 1. AI 放行 -> 仅往 AuditLogChannelId 发灰卡，不打扰 ReviewChannelId
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(77, false, ModerationRuleKind.NonOpSameThreadRepeat, [5001], [6001], t0),
                CancellationToken.None));
            Assert.Equal(1, aiCalls);
            Assert.DoesNotContain(h.Gateway.SentCards, c => c.ChannelId == ReviewChannelId);
            Assert.Single(h.Gateway.SentCards, c => c.ChannelId == AuditLogChannelId);

            var dismissedCase = h.CaseStore.GetCase(1)!;
            Assert.Equal(ModerationCaseStatus.DismissedByAi, dismissedCase.Status);

            // 2. 同规则 2 分钟内再触发 -> 被 10 分钟静默冷却拦截
            Assert.False(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(77, false, ModerationRuleKind.NonOpSameThreadRepeat, [5001], [6001], t0.AddMinutes(2)),
                CancellationToken.None));
            Assert.Equal(1, aiCalls);

            // 3. 换不同规则 -> 打破冷却重新预审
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(77, false, ModerationRuleKind.NonOpCrossThreadSweep, [5001], [6001], t0.AddMinutes(3)),
                CancellationToken.None));
            Assert.Equal(2, aiCalls);

            // 4. 管理员点灰卡上的「⬆️ 人工捞回转审」-> 转 PendingReview + 发审批卡 + 刷新灰卡
            var reopened = await h.Workflow.ReopenAiDismissedAsync(dismissedCase.CaseId, actorId: 9001, CancellationToken.None);
            Assert.True(reopened.Accepted);
            Assert.Equal(ModerationCaseStatus.PendingReview, reopened.Case!.Status);
            Assert.Single(h.Gateway.SentCards, c => c.ChannelId == ReviewChannelId);
            Assert.Contains(h.Gateway.EditedCards, e => e.ChannelId == AuditLogChannelId && e.MessageId == dismissedCase.AuditLogMessageId);

            // 5. 管理员判「❌ 误报忽略」-> DismissedByStaff + 刷新双卡 + 不记账
            var staffDismissed = await h.Workflow.DismissByStaffAsync(dismissedCase.CaseId, actorId: 9002, CancellationToken.None);
            Assert.True(staffDismissed.Accepted);
            Assert.Equal(ModerationCaseStatus.DismissedByStaff, staffDismissed.Case!.Status);
            Assert.Equal(0, h.Ledger.GetUserStatus(GuildId, 77, 7, DateTimeOffset.UtcNow).ActiveStreakCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ManualPunish_CustomOverride_RevokeWithUntimeoutAndCardSync_AndManualReset()
    {
        var dir = CreateTempDir();
        try
        {
            await using var h = CreateWorkflowHarness(dir, (_, _) => Task.FromResult(new TriageVerdict
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.High,
                Summary = "OP 恶意自顶",
            }));

            // 1. /风控 处罚 手动跳级第 3 档 + 自定义永久锁帖 -> 建单、执行、发终态双卡与脱敏公示
            var manual = await h.Workflow.CreateAndExecuteManualCaseAsync(
                guildId: GuildId,
                targetUserId: 555,
                targetDisplayName: "EvasionUser",
                actorId: 9001,
                tier: 3,
                reason: "反规避刻意卡字数顶帖",
                involvedThreadIds: [7001],
                applyOpThreadPenalty: true,
                customTimeoutMinutes: 12 * 60,
                disableTimeout: false,
                customThreadAction: ThreadEnforcementAction.ThreadLock,
                customThreadDurationMinutes: null,
                customThreadPermanent: true,
                cancellationToken: CancellationToken.None);

            Assert.True(manual.Accepted);
            Assert.Equal(ModerationCaseStatus.Executed, manual.Case!.Status);
            Assert.Equal(1, h.Rpc.LockCalls);
            Assert.Single(h.Gateway.PublicityPayloads);
            Assert.Single(h.Gateway.SentCards, c => c.ChannelId == ReviewChannelId);
            Assert.Single(h.Gateway.SentCards, c => c.ChannelId == AuditLogChannelId);
            var recordId = manual.Case.Execution!.LedgerRecordId!.Value;

            // 2. /风控 撤销（含解除禁言）-> 软撤销账本 + 解除禁言 + 联动把原 ModCase 刷新至 Revoked
            var revoked = await h.Workflow.RevokeRecordAsync(
                GuildId, recordId, actorId: 9002, reason: "核实为误判", removeTimeout: true, CancellationToken.None);
            Assert.True(revoked.Success);
            Assert.Contains("已同步解除", revoked.TimeoutNote);
            Assert.Equal(1, h.Gateway.RemoveTimeoutCalls);

            var caseAfterRevoke = h.CaseStore.GetCase(manual.Case.CaseId)!;
            Assert.Equal(ModerationCaseStatus.Revoked, caseAfterRevoke.Status);
            Assert.Contains(caseAfterRevoke.OperationLogs, l => l.Action == "撤销记录");
            Assert.Contains(h.Gateway.EditedCards, e => e.ChannelId == ReviewChannelId && e.MessageId == caseAfterRevoke.ReviewMessageId);
            Assert.Contains(h.Gateway.EditedCards, e => e.ChannelId == AuditLogChannelId && e.MessageId == caseAfterRevoke.AuditLogMessageId);

            // 3. 自动触发 -> ApproveCustomAsync（跳级第 2 档）-> /风控 清零
            var t0 = DateTimeOffset.UtcNow;
            SeedCachedMessage(h.Cache, 7002, 8002, 555, 555, "up", t0);
            await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(555, isOp: true, ModerationRuleKind.OpHighFreqSelfBump, [7002], [8002], t0),
                CancellationToken.None);
            var pending = h.CaseStore.FindPendingCase(GuildId, 555)!;

            var customApproved = await h.Workflow.ApproveCustomAsync(
                caseId: pending.CaseId,
                actorId: 9003,
                tier: 2,
                customReason: "管理核实跳级",
                customTimeoutMinutes: null,
                disableTimeout: false,
                customThreadAction: null,
                customThreadDurationMinutes: null,
                customThreadPermanent: false,
                cancellationToken: CancellationToken.None);
            Assert.True(customApproved.Accepted);
            Assert.Equal(ModerationCaseStatus.Executed, customApproved.Case!.Status);
            Assert.Equal(1, h.Rpc.PriorityAddCalls);
            Assert.Equal(1, h.Ledger.GetUserStatus(GuildId, 555, 7, DateTimeOffset.UtcNow).ActiveStreakCount);

            var resetResult = await h.Workflow.ResetUserLedgerAsync(GuildId, 555, actorId: 9003, reason: "特赦清零");
            Assert.True(resetResult.Accepted);
            Assert.Equal(0, h.Ledger.GetUserStatus(GuildId, 555, 7, DateTimeOffset.UtcNow).ActiveStreakCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task FirstTier_AutoExecute_HighConfidenceFirstOffense_AndSubsequentTriggerGoesManual()
    {
        var dir = CreateTempDir();
        try
        {
            var aiCalls = 0;
            await using var h = CreateWorkflowHarness(dir, (_, _) =>
            {
                aiCalls++;
                return Task.FromResult(new TriageVerdict
                {
                    Decision = TriageDecision.Escalate,
                    Confidence = TriageConfidence.High,
                    Summary = "**【OP高频自顶】**\n- 首次触发自顶规则",
                });
            });
            Assert.Empty(h.ConfigLoader.TryUpdate(c => c.GuildConfigs[GuildId].AutoExecuteTier1 = true));

            var t0 = DateTimeOffset.UtcNow;
            SeedCachedMessage(h.Cache, threadId: 5001, msgId: 6001, userId: 78, ownerId: 78, content: "up", t0);

            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(78, isOp: true, ModerationRuleKind.OpHighFreqSelfBump, [5001], [6001], t0),
                CancellationToken.None));

            Assert.Equal(1, aiCalls);
            var first = h.CaseStore.GetCase(1)!;
            Assert.Equal(ModerationCaseStatus.Executed, first.Status);
            Assert.NotNull(first.Execution);
            Assert.True(first.Execution.AutoExecuted);
            Assert.Equal(1, first.Execution.AppliedTier);
            Assert.Equal(1, first.Execution.LedgerRecordId);
            Assert.Single(first.Execution.ThreadSteps);
            Assert.Equal(1, h.Rpc.PriorityAddCalls);
            Assert.Null(h.CaseStore.FindPendingCase(GuildId, 78));
            Assert.Equal(1, h.Ledger.GetUserStatus(GuildId, 78, 7, DateTimeOffset.UtcNow).ActiveStreakCount);
            Assert.Contains(first.OperationLogs, l => l.Action == "自动执行第1档");
            var dm = Assert.Single(h.Gateway.DmPayloads);
            Assert.Contains("自己名下帖子", dm.Reason);

            // 第 2 次触发：已有 1 次活跃违规，不再自动执行，转为人工待审
            SeedCachedMessage(h.Cache, threadId: 5002, msgId: 6002, userId: 78, ownerId: 78, content: "顶", t0.AddMinutes(5));
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(78, isOp: true, ModerationRuleKind.OpHighFreqSelfBump, [5002], [6002], t0.AddMinutes(5)),
                CancellationToken.None));
            Assert.Equal(2, aiCalls);
            var second = h.CaseStore.FindPendingCase(GuildId, 78);
            Assert.NotNull(second);
            Assert.Equal(2, second.CaseId);
            Assert.Equal(ModerationCaseStatus.PendingReview, second.Status);
            Assert.False(second.Execution?.AutoExecuted ?? false);
            Assert.Equal(1, h.Ledger.GetUserStatus(GuildId, 78, 7, DateTimeOffset.UtcNow).ActiveStreakCount);

            // 第 3 次在待审期间触发：合并进第 2 张待审单，不重复调 AI
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(78, isOp: true, ModerationRuleKind.OpGhostBump, [5002], [6002], t0.AddMinutes(6)),
                CancellationToken.None));
            Assert.Equal(2, aiCalls);
            var merged = h.CaseStore.GetCase(2)!;
            Assert.Equal(2, merged.TriggeredRules.Count);
            Assert.Empty(h.Gateway.PublicityPayloads);

            // 自动执行产生的账本记录可被 /风控 撤销，并联动将自动执行单据标为 Revoked
            var revoked = await h.Workflow.RevokeRecordAsync(
                GuildId,
                recordId: first.Execution.LedgerRecordId!.Value,
                actorId: 9001,
                reason: "误判测试",
                removeTimeout: false,
                CancellationToken.None);
            Assert.True(revoked.Success);
            Assert.Equal(ModerationCaseStatus.Revoked, h.CaseStore.GetCase(1)!.Status);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task FirstTier_AutoExecute_MergesSameBurstLateTriggerIntoExecutedCase()
    {
        var dir = CreateTempDir();
        try
        {
            var aiCalls = 0;
            await using var h = CreateWorkflowHarness(dir, (_, _) =>
            {
                aiCalls++;
                return Task.FromResult(new TriageVerdict
                {
                    Decision = TriageDecision.Escalate,
                    Confidence = TriageConfidence.High,
                    Summary = "**【同贴重复刷屏】**\n- 同一连续刷屏串",
                });
            });
            Assert.Empty(h.ConfigLoader.TryUpdate(c => c.GuildConfigs[GuildId].AutoExecuteTier1 = true));

            var t0 = DateTimeOffset.UtcNow;
            SeedCachedMessage(h.Cache, 5301, 7001, 83, 999, "111", t0);
            SeedCachedMessage(h.Cache, 5301, 7002, 83, 999, "111", t0.AddSeconds(1));
            SeedCachedMessage(h.Cache, 5301, 7003, 83, 999, "111", t0.AddSeconds(2));

            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(83, false, ModerationRuleKind.NonOpSameThreadRepeat, [5301], [7001, 7002, 7003], t0.AddSeconds(2)),
                CancellationToken.None));
            var first = h.CaseStore.GetCase(1)!;
            Assert.Equal(ModerationCaseStatus.Executed, first.Status);
            Assert.Equal(3, first.EvidenceSnapshots.Count);
            Assert.Equal(1, aiCalls);

            // 同一次连续刷屏的后续第 4 条：虽然此时已有 1 次违规，但证据与刚自动执行的单据重叠，应合并回原单而非开第 2 张单
            SeedCachedMessage(h.Cache, 5301, 7004, 83, 999, "111", t0.AddSeconds(3));
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(83, false, ModerationRuleKind.NonOpSameThreadRepeat, [5301], [7001, 7002, 7003, 7004], t0.AddSeconds(3)),
                CancellationToken.None));

            Assert.Equal(1, aiCalls);
            Assert.Null(h.CaseStore.FindPendingCase(GuildId, 83));
            Assert.Null(h.CaseStore.GetCase(2));
            var merged = h.CaseStore.GetCase(1)!;
            Assert.Equal(ModerationCaseStatus.Executed, merged.Status);
            Assert.Equal(4, merged.EvidenceSnapshots.Count);
            Assert.Contains(merged.OperationLogs, l => l.Action == "合并同事件证据");
            Assert.Equal(1, h.Ledger.GetUserStatus(GuildId, 83, 7, DateTimeOffset.UtcNow).ActiveStreakCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task RecentExecutedAndStaffDismissed_MergeOverlappingSameEventTrigger()
    {
        var dir = CreateTempDir();
        try
        {
            var aiCalls = 0;
            await using var h = CreateWorkflowHarness(dir, (_, _) =>
            {
                aiCalls++;
                return Task.FromResult(new TriageVerdict
                {
                    Decision = TriageDecision.Escalate,
                    Confidence = TriageConfidence.High,
                    Summary = "**【同贴重复刷屏】**\n- 需要人工审批",
                });
            });
            var t0 = DateTimeOffset.UtcNow;

            // 1. 管理员手动审批执行后的同事件后续触发 -> 合并回已执行单据
            SeedCachedMessage(h.Cache, 5401, 7101, 84, 999, "111", t0);
            SeedCachedMessage(h.Cache, 5401, 7102, 84, 999, "111", t0.AddSeconds(1));
            SeedCachedMessage(h.Cache, 5401, 7103, 84, 999, "111", t0.AddSeconds(2));
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(84, false, ModerationRuleKind.NonOpSameThreadRepeat, [5401], [7101, 7102, 7103], t0.AddSeconds(2)),
                CancellationToken.None));
            var pending1 = h.CaseStore.FindPendingCase(GuildId, 84)!;
            Assert.NotNull(pending1);
            Assert.Equal(1, aiCalls);

            var approved = await h.Workflow.ApproveRecommendedAsync(pending1.CaseId, actorId: 9001, CancellationToken.None);
            Assert.True(approved.Accepted);
            Assert.Equal(ModerationCaseStatus.Executed, approved.Case!.Status);
            Assert.False(approved.Case.Execution!.AutoExecuted);

            SeedCachedMessage(h.Cache, 5401, 7104, 84, 999, "111", t0.AddSeconds(3));
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(84, false, ModerationRuleKind.NonOpSameThreadRepeat, [5401], [7101, 7102, 7103, 7104], t0.AddSeconds(3)),
                CancellationToken.None));
            Assert.Equal(1, aiCalls);
            Assert.Null(h.CaseStore.FindPendingCase(GuildId, 84));
            Assert.Null(h.CaseStore.GetCase(2));
            var mergedExecuted = h.CaseStore.GetCase(pending1.CaseId)!;
            Assert.Equal(ModerationCaseStatus.Executed, mergedExecuted.Status);
            Assert.Equal(4, mergedExecuted.EvidenceSnapshots.Count);
            Assert.Contains(mergedExecuted.OperationLogs, l => l.Action == "合并同事件证据");
            Assert.Equal(1, h.Ledger.GetUserStatus(GuildId, 84, 7, DateTimeOffset.UtcNow).ActiveStreakCount);

            // 2. 管理员判定误报忽略后的同事件后续触发 -> 合并回 DismissedByStaff 单据，不再新开卡
            SeedCachedMessage(h.Cache, 5501, 7201, 85, 999, "222", t0.AddSeconds(10));
            SeedCachedMessage(h.Cache, 5501, 7202, 85, 999, "222", t0.AddSeconds(11));
            SeedCachedMessage(h.Cache, 5501, 7203, 85, 999, "222", t0.AddSeconds(12));
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(85, false, ModerationRuleKind.NonOpSameThreadRepeat, [5501], [7201, 7202, 7203], t0.AddSeconds(12)),
                CancellationToken.None));
            var pending2 = h.CaseStore.FindPendingCase(GuildId, 85)!;
            Assert.NotNull(pending2);
            Assert.Equal(2, aiCalls);

            var dismissed = await h.Workflow.DismissByStaffAsync(pending2.CaseId, actorId: 9001, CancellationToken.None);
            Assert.True(dismissed.Accepted);
            Assert.Equal(ModerationCaseStatus.DismissedByStaff, dismissed.Case!.Status);

            SeedCachedMessage(h.Cache, 5501, 7204, 85, 999, "222", t0.AddSeconds(13));
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(85, false, ModerationRuleKind.NonOpSameThreadRepeat, [5501], [7201, 7202, 7203, 7204], t0.AddSeconds(13)),
                CancellationToken.None));
            Assert.Equal(2, aiCalls);
            Assert.Null(h.CaseStore.FindPendingCase(GuildId, 85));
            Assert.Null(h.CaseStore.GetCase(3));
            var mergedDismissed = h.CaseStore.GetCase(pending2.CaseId)!;
            Assert.Equal(ModerationCaseStatus.DismissedByStaff, mergedDismissed.Status);
            Assert.Equal(4, mergedDismissed.EvidenceSnapshots.Count);
            Assert.Contains(mergedDismissed.OperationLogs, l => l.Action == "合并同事件证据");
            Assert.Equal(0, h.Ledger.GetUserStatus(GuildId, 85, 7, DateTimeOffset.UtcNow).ActiveStreakCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task FirstTier_AutoExecute_RequiresEnabledActiveModeAndHighConfidence()
    {
        // 1. 中等置信度不自动执行
        var dir1 = CreateTempDir();
        try
        {
            await using var h = CreateWorkflowHarness(dir1, (_, _) => Task.FromResult(new TriageVerdict
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.Medium,
                Summary = "【轻度取卡扫楼】\n- 需要人工复核",
            }));
            Assert.Empty(h.ConfigLoader.TryUpdate(c => c.GuildConfigs[GuildId].AutoExecuteTier1 = true));
            var t0 = DateTimeOffset.UtcNow;
            SeedCachedMessage(h.Cache, 5101, 6101, 81, 999, "顶", t0);

            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(81, false, ModerationRuleKind.NonOpCrossThreadSweep, [5101], [6101], t0),
                CancellationToken.None));

            var pending = h.CaseStore.FindPendingCase(GuildId, 81);
            Assert.NotNull(pending);
            Assert.Null(pending.Execution);
            Assert.Empty(h.Gateway.DmPayloads);
            Assert.Equal(0, h.Ledger.GetUserStatus(GuildId, 81, 7, DateTimeOffset.UtcNow).ActiveStreakCount);
        }
        finally
        {
            TryDeleteDir(dir1);
        }

        // 2. ObserveOnly 模式不执行自动处罚
        var dir2 = CreateTempDir();
        try
        {
            await using var h = CreateWorkflowHarness(dir2, (_, _) => Task.FromResult(new TriageVerdict
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.High,
                Summary = "**【OP高频自顶】**\n- 观察模式下仅出卡",
            }));
            Assert.Empty(h.ConfigLoader.TryUpdate(c =>
            {
                c.GuildConfigs[GuildId].AutoExecuteTier1 = true;
                c.GuildConfigs[GuildId].Mode = ModerationMode.ObserveOnly;
            }));
            var t0 = DateTimeOffset.UtcNow;
            SeedCachedMessage(h.Cache, 5201, 6201, 82, 999, "顶", t0);

            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(82, false, ModerationRuleKind.NonOpCrossThreadSweep, [5201], [6201], t0),
                CancellationToken.None));

            var pending = h.CaseStore.FindPendingCase(GuildId, 82);
            Assert.NotNull(pending);
            Assert.Null(pending.Execution);
            Assert.Empty(h.Gateway.DmPayloads);
            Assert.Equal(0, h.Ledger.GetUserStatus(GuildId, 82, 7, DateTimeOffset.UtcNow).ActiveStreakCount);
        }
        finally
        {
            TryDeleteDir(dir2);
        }
    }

    [Fact]
    public async Task HandleMessageDeleted_ResolvesFromCacheWithoutSocketThread_AndFiltersInvalidTargets()
    {
        var dir = CreateTempDir();
        try
        {
            await using var h = CreateWorkflowHarness(dir, (_, _) => Task.FromResult(new TriageVerdict
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.High,
                Summary = "幽灵顶帖确认",
            }));

            var t0 = DateTimeOffset.UtcNow;
            // 监控论坛内 OP 的两条消息
            SeedCachedMessage(h.Cache, threadId: 7001, msgId: 8001, userId: 55, ownerId: 55, content: ".", t0);
            SeedCachedMessage(h.Cache, threadId: 7001, msgId: 8002, userId: 55, ownerId: 55, content: ".", t0.AddMinutes(2));

            // 非白名单论坛的消息（模拟配置移除后仍在缓存中的旧消息）
            SeedCachedMessage(h.Cache, threadId: 7999, msgId: 8999, userId: 55, ownerId: 55, content: ".", t0, forumChannelId: ForumId + 999);

            // 未缓存消息、频道 ID 不匹配、非白名单论坛均应跳过
            Assert.False(await h.Workflow.HandleMessageDeletedForTestAsync(999999, 7001, t0.AddSeconds(10), CancellationToken.None));
            Assert.False(await h.Workflow.HandleMessageDeletedForTestAsync(8001, 7002, t0.AddSeconds(10), CancellationToken.None));
            Assert.False(await h.Workflow.HandleMessageDeletedForTestAsync(8999, 7999, t0.AddSeconds(10), CancellationToken.None));

            // 脱离 Discord.Net SocketThreadChannel 缓存，仅凭 messageId + channelId 反查命中并完成幽灵顶帖追踪
            Assert.True(await h.Workflow.HandleMessageDeletedForTestAsync(8001, 7001, t0.AddSeconds(10), CancellationToken.None));
            Assert.True(await h.Workflow.HandleMessageDeletedForTestAsync(8002, 7001, t0.AddMinutes(2).AddSeconds(10), CancellationToken.None));

            var triggers = h.GhostTracker.ProcessDueChecks(t0.AddMinutes(20), _ => new RuleThresholds());
            var trigger = Assert.Single(triggers);
            Assert.True(trigger.IsOpViolation);
            Assert.Contains(ModerationRuleKind.OpGhostBump, trigger.MatchedRules);
            Assert.Equal([8001UL, 8002UL], trigger.EvidenceMessageIds);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ModerationMode_ObserveOnlyAndReadOnly_EnforceDetectionAndWriteGuardsWithHotSwitch()
    {
        var dir = CreateTempDir();
        try
        {
            var aiCalls = 0;
            var nextDecision = TriageDecision.Escalate;
            await using var h = CreateWorkflowHarness(dir, (_, _) =>
            {
                aiCalls++;
                return Task.FromResult(new TriageVerdict
                {
                    Decision = nextDecision,
                    Confidence = TriageConfidence.High,
                    Summary = "模式测试预审结论",
                });
            });

            var t0 = DateTimeOffset.UtcNow;
            SeedCachedMessage(h.Cache, threadId: 5101, msgId: 6101, userId: 401, ownerId: 401, content: "顶", t0);
            SeedCachedMessage(h.Cache, threadId: 5102, msgId: 6102, userId: 402, ownerId: 999, content: "哈哈", t0);

            // 1. 热切换到 ObserveOnly：规则触发与 AI 预审照常运行并出待审卡 + 灰卡
            Assert.Empty(h.ConfigLoader.TryUpdate(cfg => cfg.GuildConfigs[GuildId].Mode = ModerationMode.ObserveOnly));

            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(401, isOp: true, ModerationRuleKind.OpHighFreqSelfBump, [5101], [6101], t0),
                CancellationToken.None));
            Assert.Equal(1, aiCalls);
            var pendingCase = h.CaseStore.FindPendingCase(GuildId, 401);
            Assert.NotNull(pendingCase);
            Assert.Single(pendingCase.EvidenceSnapshots); // 完整证据快照正常保留

            nextDecision = TriageDecision.Dismiss;
            Assert.True(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(402, isOp: false, ModerationRuleKind.NonOpSameThreadRepeat, [5102], [6102], t0),
                CancellationToken.None));
            Assert.Equal(2, aiCalls);
            var dismissedByAi = h.CaseStore.GetCase(2)!;
            Assert.Equal(ModerationCaseStatus.DismissedByAi, dismissedByAi.Status);

            // ObserveOnly 下全部审单写操作与 /风控 写命令均被拦截，不改状态、不写账本、不调 RPC/Discord
            var approveRes = await h.Workflow.ApproveRecommendedAsync(pendingCase.CaseId, actorId: 9001, CancellationToken.None);
            Assert.False(approveRes.Accepted);
            Assert.Contains("仅观察模式", approveRes.Error);

            var customRes = await h.Workflow.ApproveCustomAsync(
                pendingCase.CaseId, actorId: 9001, tier: 2, customReason: "test",
                customTimeoutMinutes: null, disableTimeout: false, customThreadAction: null,
                customThreadDurationMinutes: null, customThreadPermanent: false, CancellationToken.None);
            Assert.False(customRes.Accepted);
            Assert.Contains("仅观察模式", customRes.Error);

            var dismissRes = await h.Workflow.DismissByStaffAsync(pendingCase.CaseId, actorId: 9001, CancellationToken.None);
            Assert.False(dismissRes.Accepted);
            Assert.Contains("仅观察模式", dismissRes.Error);

            var reopenRes = await h.Workflow.ReopenAiDismissedAsync(dismissedByAi.CaseId, actorId: 9001, CancellationToken.None);
            Assert.False(reopenRes.Accepted);
            Assert.Contains("仅观察模式", reopenRes.Error);

            var retryRes = await h.Workflow.RetryFailedCaseAsync(pendingCase.CaseId, actorId: 9001, CancellationToken.None);
            Assert.False(retryRes.Accepted);
            Assert.Contains("仅观察模式", retryRes.Error);

            var resolveRes = await h.Workflow.MarkManuallyResolvedAsync(pendingCase.CaseId, actorId: 9001, CancellationToken.None);
            Assert.False(resolveRes.Accepted);
            Assert.Contains("仅观察模式", resolveRes.Error);

            var manualRes = await h.Workflow.CreateAndExecuteManualCaseAsync(
                GuildId, targetUserId: 403, targetDisplayName: "U403", actorId: 9001, tier: 1,
                reason: "manual", involvedThreadIds: [], applyOpThreadPenalty: false,
                customTimeoutMinutes: null, disableTimeout: false, customThreadAction: null,
                customThreadDurationMinutes: null, customThreadPermanent: false, CancellationToken.None);
            Assert.False(manualRes.Accepted);
            Assert.Contains("仅观察模式", manualRes.Error);

            var revokeRes = await h.Workflow.RevokeRecordAsync(GuildId, recordId: 1, actorId: 9001, reason: "r", removeTimeout: false, CancellationToken.None);
            Assert.False(revokeRes.Success);
            Assert.Contains("仅观察模式", revokeRes.Error);

            var resetRes = await h.Workflow.ResetUserLedgerAsync(GuildId, userId: 401, actorId: 9001, reason: "r");
            Assert.False(resetRes.Accepted);
            Assert.Contains("仅观察模式", resetRes.Error);

            Assert.Equal(ModerationCaseStatus.PendingReview, h.CaseStore.GetCase(pendingCase.CaseId)!.Status);
            Assert.Equal(ModerationCaseStatus.DismissedByAi, h.CaseStore.GetCase(dismissedByAi.CaseId)!.Status);
            Assert.Equal(0, h.Rpc.PriorityAddCalls);
            Assert.Equal(0, h.Rpc.LockCalls);
            Assert.Empty(h.Gateway.PublicityPayloads);
            Assert.Equal(0, h.Ledger.GetUserStatus(GuildId, 401, 7, DateTimeOffset.UtcNow).ActiveStreakCount);

            // 2. 热切换到 ReadOnly：
            //    a) 删帖仅标记本地缓存 IsDeleted，不查 Audit Log、不登记幽灵顶帖；
            //    b) 到期幽灵顶帖巡检跳过，不产生触发；
            //    c) 在途触发直接丢弃，零 AI 调用、零新卡片；
            //    d) 写操作同样被拦截并提示只读模式。
            Assert.Empty(h.ConfigLoader.TryUpdate(cfg => cfg.GuildConfigs[GuildId].Mode = ModerationMode.ReadOnly));

            SeedCachedMessage(h.Cache, threadId: 5103, msgId: 6103, userId: 405, ownerId: 405, content: ".", t0);
            Assert.False(await h.Workflow.HandleMessageDeletedForTestAsync(6103, 5103, t0.AddSeconds(10), CancellationToken.None));
            Assert.Equal(0, h.Auditor.Calls);
            Assert.NotNull(h.Cache.GetMessage(GuildId, 6103)!.DeletedAt);
            Assert.Equal(0, h.Workflow.RunGhostScanOnce(t0.AddMinutes(30)));

            nextDecision = TriageDecision.Escalate;
            var sentBeforeReadOnly = h.Gateway.SentCards.Count;
            Assert.False(await h.Workflow.ProcessTriggerForTestAsync(
                MakeTrigger(405, isOp: true, ModerationRuleKind.OpHighFreqSelfBump, [5103], [6103], t0),
                CancellationToken.None));
            Assert.Equal(2, aiCalls);
            Assert.Equal(sentBeforeReadOnly, h.Gateway.SentCards.Count);

            var readOnlyApprove = await h.Workflow.ApproveRecommendedAsync(pendingCase.CaseId, actorId: 9001, CancellationToken.None);
            Assert.False(readOnlyApprove.Accepted);
            Assert.Contains("只读模式", readOnlyApprove.Error);

            // 3. 热切回 Active：刚才在 ObserveOnly 期间产生的待审单据立即可正常审批执行
            Assert.Empty(h.ConfigLoader.TryUpdate(cfg => cfg.GuildConfigs[GuildId].Mode = ModerationMode.Active));
            var executed = await h.Workflow.ApproveRecommendedAsync(pendingCase.CaseId, actorId: 9001, CancellationToken.None);
            Assert.True(executed.Accepted);
            Assert.Equal(ModerationCaseStatus.Executed, executed.Case!.Status);
            Assert.Equal(1, h.Rpc.PriorityAddCalls);
            Assert.Equal(1, h.Ledger.GetUserStatus(GuildId, 401, 7, DateTimeOffset.UtcNow).ActiveStreakCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static void SeedCachedMessage(
        ForumMessageCache cache, ulong threadId, ulong msgId, ulong userId, ulong ownerId, string content, DateTimeOffset at, ulong? forumChannelId = null)
    {
        var actualForumId = forumChannelId ?? ForumId;
        var meta = new CachedThreadMeta
        {
            ThreadId = threadId,
            GuildId = GuildId,
            ForumChannelId = actualForumId,
            ForumName = "测试区",
            Title = $"帖{threadId}",
            OwnerId = ownerId,
            CreatedAt = at.AddHours(-1),
            UpdatedAt = at,
        };
        var msg = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = msgId,
            GuildId = GuildId,
            ForumChannelId = actualForumId,
            ThreadId = threadId,
            AuthorId = userId,
            AuthorDisplayName = $"User{userId}",
            CreatedAt = at,
            Content = content,
        });
        cache.RecordMessage(msg, meta, new RuleThresholds());
    }

    private static DetectionTrigger MakeTrigger(
        ulong userId,
        bool isOp,
        ModerationRuleKind rule,
        List<ulong> threads,
        List<ulong> messages,
        DateTimeOffset at) => new()
    {
        GuildId = GuildId,
        UserId = userId,
        UserDisplayName = $"User{userId}",
        IsOpViolation = isOp,
        MatchedRules = [rule],
        InvolvedThreadIds = threads,
        EvidenceMessageIds = messages,
        TriggerThreadId = threads[0],
        TriggerMessageId = messages[0],
        DetectedAt = at,
        Summary = $"{rule.DescribeForStaff()} 触发",
    };

    private static WorkflowHarness CreateWorkflowHarness(
        string dir,
        Func<AiAgentRequest, CancellationToken, Task<TriageVerdict>> aiHandler)
    {
        var logger = new LoggerBuilder().SetLoggerName($"WfTest-{Guid.NewGuid():N}").Build();
        var cfgPath = Path.Combine(dir, "wf-config.json");
        File.WriteAllText(cfgPath, $$"""
            {
              "DeployerConfig": {
                "DeployerIds": [1],
                "PrimaryMaintainerId": 1,
                "LogChannelId": 1
              },
              "AiConfig": {
                "Enabled": true,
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
                  "StaffRoleIds": [10],
                  "ExemptRoleIds": [],
                  "ReviewChannelId": {{ReviewChannelId}},
                  "AuditLogChannelId": {{AuditLogChannelId}},
                  "PublicityChannelId": {{PublicityChannelId}}
                }
              }
            }
            """);

        var configLoader = new ConfigLoader<ModerationConfig>(logger, cfgPath);
        var msgStore = new DocumentStore<MessageWindowDocument>("WfMsg", ModerationJsonContext.Relaxed.MessageWindowDocument, ex => logger.Error(ex, "err"), true, dir);
        var ledgerStore = new DocumentStore<ViolationLedgerDocument>("WfLedger", ModerationJsonContext.Relaxed.ViolationLedgerDocument, ex => logger.Error(ex, "err"), true, dir);

        var cache = new ForumMessageCache(logger, msgStore);
        var ruleEngine = new RuleDetectionEngine(cache);
        var auditor = new NoOpAuditor();
        var ghostTracker = new GhostBumpTracker(logger, cache, ruleEngine, auditor);
        var ledger = new ViolationLedgerService(logger, ledgerStore);
        var caseStore = new ModerationCaseStore(
            logger,
            new ModerationCaseLocalData(logger, Path.Combine(dir, "ModerationCases")));
        var rpc = new CountingArchiveRpc();
        var gateway = new RecordingDiscordGateway();
        var triage = new ModerationTriageService(logger, configLoader, new StubAiRunner(aiHandler), cache, ledger);
        var executor = new EnforcementExecutor(logger, caseStore, ledger, rpc, gateway);
        var workflow = new ModerationWorkflowService(logger, configLoader, cache, ruleEngine, ghostTracker, triage, ledger, caseStore, executor, gateway);

        return new WorkflowHarness(logger, configLoader, auditor, msgStore, ledgerStore, cache, ghostTracker, ledger, caseStore, rpc, gateway, workflow);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lunarium-mod-wf-" + Guid.NewGuid().ToString("N")[..8]);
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

    private sealed class NoOpAuditor : IGhostDeleteAuditor
    {
        public int Calls { get; private set; }

        public Task<DeleteActorKind> ResolveDeleteActorAsync(ulong guildId, ulong threadId, ulong authorId, DateTimeOffset deletedAt, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(DeleteActorKind.Self);
        }
    }

    private sealed class StubAiRunner(Func<AiAgentRequest, CancellationToken, Task<TriageVerdict>> handler) : IAiAgentRunner
    {
        public bool IsAvailable => true;

        public async Task<AiAgentResult<T>> RunAsync<T>(AiAgentRequest request, JsonTypeInfo<T> outputTypeInfo, CancellationToken cancellationToken = default)
        {
            var verdict = await handler(request, cancellationToken);
            return new AiAgentResult<T>
            {
                Output = (T)(object)verdict,
                RawText = "{}",
                TotalUsage = new AiUsage { InputTokens = 50, OutputTokens = 20 },
                TurnsUsed = 1,
                Traces = [],
                Model = "deepseek-flash",
                Duration = TimeSpan.FromMilliseconds(5),
            };
        }
    }

    private sealed class CountingArchiveRpc : IArchiveRpcClient
    {
        public int PriorityAddCalls { get; private set; }
        public int LockCalls { get; private set; }

        public Task<RpcCallResult<PriorityArchiveAddResponse>> AddPriorityArchiveAsync(PriorityArchiveAddRequest request, CancellationToken cancellationToken = default)
        {
            PriorityAddCalls++;
            return Task.FromResult(new RpcCallResult<PriorityArchiveAddResponse>(true, HttpStatusCode.OK, new PriorityArchiveAddResponse()));
        }

        public Task<RpcCallResult<SimpleArchiveResponse>> RemovePriorityArchiveAsync(PriorityArchiveRemoveRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RpcCallResult<SimpleArchiveResponse>(true, HttpStatusCode.OK, new SimpleArchiveResponse()));

        public Task<RpcCallResult<ThreadLockResponse>> LockThreadAsync(ThreadLockRequest request, CancellationToken cancellationToken = default)
        {
            LockCalls++;
            return Task.FromResult(new RpcCallResult<ThreadLockResponse>(true, HttpStatusCode.OK, new ThreadLockResponse()));
        }

        public Task<RpcCallResult<ThreadUnlockResponse>> UnlockThreadAsync(ThreadUnlockRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RpcCallResult<ThreadUnlockResponse>(true, HttpStatusCode.OK, new ThreadUnlockResponse()));
    }

    private sealed class RecordingDiscordGateway : IDiscordEnforcementGateway
    {
        private ulong _nextMsgId = 900000;

        public List<(ulong ChannelId, ulong MessageId)> SentCards { get; } = [];
        public List<(ulong ChannelId, ulong MessageId)> EditedCards { get; } = [];
        public List<PublicityPayload> PublicityPayloads { get; } = [];
        public List<DmReminderPayload> DmPayloads { get; } = [];
        public int RemoveTimeoutCalls { get; private set; }

        public Task<(bool Sent, string? Error)> SendDmReminderAsync(DmReminderPayload payload, CancellationToken cancellationToken)
        {
            DmPayloads.Add(payload);
            return Task.FromResult((true, (string?)null));
        }

        public Task<(bool Success, string? Error)> ApplyTimeoutAsync(ulong guildId, ulong userId, TimeSpan duration, string auditReason, CancellationToken cancellationToken) =>
            Task.FromResult((true, (string?)null));

        public Task<(bool Success, string? Error)> RemoveTimeoutAsync(ulong guildId, ulong userId, string auditReason, CancellationToken cancellationToken)
        {
            RemoveTimeoutCalls++;
            return Task.FromResult((true, (string?)null));
        }

        public Task<(ulong MessageId, string? Error)> SendPublicityAsync(ulong channelId, PublicityPayload payload, CancellationToken cancellationToken)
        {
            PublicityPayloads.Add(payload);
            return Task.FromResult((++_nextMsgId, (string?)null));
        }

        public Task<(ulong MessageId, string? Error)> SendCardAsync(ulong channelId, MessageComponent card, CancellationToken cancellationToken)
        {
            var id = ++_nextMsgId;
            SentCards.Add((channelId, id));
            return Task.FromResult((id, (string?)null));
        }

        public Task<bool> EditCardAsync(ulong channelId, ulong messageId, MessageComponent card, CancellationToken cancellationToken)
        {
            EditedCards.Add((channelId, messageId));
            return Task.FromResult(true);
        }

        public Task<ulong> FetchThreadOwnerIdAsync(ulong threadId, CancellationToken cancellationToken) =>
            Task.FromResult(0UL);
    }

    private sealed class WorkflowHarness(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        NoOpAuditor auditor,
        DocumentStore<MessageWindowDocument> msgStore,
        DocumentStore<ViolationLedgerDocument> ledgerStore,
        ForumMessageCache cache,
        GhostBumpTracker ghostTracker,
        ViolationLedgerService ledger,
        ModerationCaseStore caseStore,
        CountingArchiveRpc rpc,
        RecordingDiscordGateway gateway,
        ModerationWorkflowService workflow) : IAsyncDisposable
    {
        public ConfigLoader<ModerationConfig> ConfigLoader { get; } = configLoader;
        public NoOpAuditor Auditor { get; } = auditor;
        public ForumMessageCache Cache { get; } = cache;
        public GhostBumpTracker GhostTracker { get; } = ghostTracker;
        public ViolationLedgerService Ledger { get; } = ledger;
        public ModerationCaseStore CaseStore { get; } = caseStore;
        public CountingArchiveRpc Rpc { get; } = rpc;
        public RecordingDiscordGateway Gateway { get; } = gateway;
        public ModerationWorkflowService Workflow { get; } = workflow;

        public async ValueTask DisposeAsync()
        {
            await Workflow.DisposeAsync();
            await Cache.DisposeAsync();
            await Ledger.DisposeAsync();
            await CaseStore.DisposeAsync();
            await msgStore.DisposeAsync();
            await ledgerStore.DisposeAsync();
            if (logger is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }
}
