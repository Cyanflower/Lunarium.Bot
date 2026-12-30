using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Discord;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Moderation.Component;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Bot.Proto.Archive;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class MagiCouncilAndScriptPenaltyTests
{
    private const ulong GuildId = 10001UL;
    private const ulong ReviewChannelId = 40001UL;
    private const ulong AuditLogChannelId = 40002UL;
    private const ulong PublicityChannelId = 40003UL;
    private const ulong ForumId = 20001UL;
    private const ulong ThreadId = 30001UL;
    private const ulong PartnerThreadId = 30002UL;
    private const ulong SuspectId = 70001UL;
    private const ulong PartnerId = 70002UL;
    private const ulong StaffActorId = 90001UL;

    [Fact]
    public async Task MagiCouncil_FastPath_WarmsPrefix1Then2_UsesUnifiedJsonObject_AndSkipsR2()
    {
        var env = await CreateTestEnvAsync();
        try
        {
            var trigger = SeedConversationAndTrigger(env.Cache, env.Now);
            var callLog = new List<(string Stage, string Instructions, string DossierPrefix, AiOutputFormat Output, int Order)>();
            var activeAtMillStart = new List<string>();
            var seq = 0;
            var kantCompleted = false;

            var aiClient = new StubAiClient(async (req, _) =>
            {
                var order = Interlocked.Increment(ref seq);
                var stage = DetectStage(req.Input);
                var dossierPrefix = req.Input.Split("\n\n## ")[0];
                lock (callLog)
                {
                    callLog.Add((stage, req.Instructions ?? string.Empty, dossierPrefix, req.Output, order));
                    if (stage is "MILL-2 R1" or "ARISTOTLE-3 R1")
                    {
                        activeAtMillStart.Add(kantCompleted ? "AFTER_KANT" : "BEFORE_KANT");
                    }
                }

                await Task.Yield();
                if (stage == "KANT-1 R1")
                {
                    await Task.Delay(25);
                    kantCompleted = true;
                }

                return stage switch
                {
                    "KANT-1 R1" => MakeCompletion("""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"KANT 意见","statement":"硬超限","challenge":"无","evidence_requests":[]}""", 100, 0),
                    "MILL-2 R1" => MakeCompletion("""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"MILL 意见","statement":"须纠偏","challenge":"无","evidence_requests":[]}""", 100, 92),
                    "ARISTOTLE-3 R1" => MakeCompletion("""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"ARISTOTLE 意见","statement":"首档提醒","challenge":"无","evidence_requests":[]}""", 100, 92),
                    "SOLOMON-0 Final" => MakeCompletion("""{"decision":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【老帖单帖超频】**\n- 一致立案温和提醒","minority_response":"三方 3:0 一致"}""", 140, 120),
                    _ => throw new InvalidOperationException($"Unexpected stage: {stage}"),
                };
            });

            var triage = new ModerationTriageService(
                env.Logger, env.ConfigLoader, new UnavailableAgentRunner(), env.Cache, env.Ledger, aiClient, env.ScriptPenalties);

            var outcome = await triage.EvaluateAsync(trigger, cleanResetDays: 7, CancellationToken.None);

            Assert.True(outcome.ShouldEscalate);
            Assert.NotNull(outcome.Snapshot.Council);
            Assert.False(outcome.Snapshot.Council!.Debated);
            Assert.Equal(4, outcome.Snapshot.Council.CallsCount);
            Assert.True(outcome.Snapshot.Council.IsUnanimousEscalate);
            Assert.Equal(3, outcome.Snapshot.Council.FinalEscalateCount);
            Assert.Equal(0, outcome.Snapshot.Council.FinalDismissCount);
            Assert.False(outcome.Snapshot.ScriptSuspected);
            Assert.Equal(["AFTER_KANT", "AFTER_KANT"], activeAtMillStart);

            // 全部 4 次调用共享完全一致的 Instructions、JsonObject 格式与卷宗前缀
            Assert.Equal(4, callLog.Count);
            Assert.All(callLog, c =>
            {
                Assert.Equal(MagiCouncilPrompts.SharedInstructions, c.Instructions);
                Assert.Equal(AiOutputFormatKind.JsonObject, c.Output.Kind);
                Assert.Equal(callLog[0].DossierPrefix, c.DossierPrefix);
            });
            Assert.Equal("KANT-1 R1", callLog[0].Stage);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task MagiCouncil_DebatePath_FulfillsDeclarativeEvidenceRequests_AndTracksMindChanges()
    {
        var env = await CreateTestEnvAsync();
        try
        {
            var trigger = SeedConversationAndTrigger(env.Cache, env.Now);
            var seenR2Inputs = new ConcurrentBag<string>();
            var solomonInput = string.Empty;

            var aiClient = new StubAiClient((req, _) =>
            {
                var stage = DetectStage(req.Input);
                if (stage.EndsWith(" R2", StringComparison.Ordinal))
                {
                    seenR2Inputs.Add(req.Input);
                }

                if (stage == "SOLOMON-0 Final")
                {
                    solomonInput = req.Input;
                }

                var json = stage switch
                {
                    "KANT-1 R1" => $$"""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":true,"script_suspected":false,"one_liner":"K1","statement":"疑似互顶","challenge":"查对方","evidence_requests":[{"tool":"get_user_recent_messages","target_id":"{{PartnerId}}","around_message_id":"","reason":"核查对方24h互顶"},{"tool":"get_thread_context","target_id":"999999999","around_message_id":"","reason":"幻觉不存在帖"}]}""",
                    "MILL-2 R1" => """{"vote":"Dismiss","confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"M1","statement":"暂放行","challenge":"无","evidence_requests":[]}""",
                    "ARISTOTLE-3 R1" => """{"vote":"Dismiss","confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"A1","statement":"语境温和","challenge":"无","evidence_requests":[]}""",
                    "KANT-1 R2" => """{"revised_vote":"Escalate","revised_confidence":"High","anti_evasion_suspected":true,"script_suspected":false,"changed_mind":false,"rebuttal":"坚持互顶","revised_one_liner":"K2"}""",
                    "MILL-2 R2" => """{"revised_vote":"Escalate","revised_confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":true,"rebuttal":"看补证后改票","revised_one_liner":"M2 改票"}""",
                    "ARISTOTLE-3 R2" => """{"revised_vote":"Dismiss","revised_confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"仍主张放行","revised_one_liner":"A2"}""",
                    "SOLOMON-0 Final" => """{"decision":"Escalate","confidence":"Medium","anti_evasion_suspected":true,"script_suspected":false,"anti_evasion_note":"存在双向互顶","summary":"**【定向集中帮顶】**\n- 2:1 立案人工复核","minority_response":"正面回应 ARISTOTLE-3"}""",
                    _ => throw new InvalidOperationException($"Unexpected stage: {stage}"),
                };
                return Task.FromResult(MakeCompletion(json, 150, 100));
            });

            var triage = new ModerationTriageService(
                env.Logger, env.ConfigLoader, new UnavailableAgentRunner(), env.Cache, env.Ledger, aiClient, env.ScriptPenalties);

            var outcome = await triage.EvaluateAsync(trigger, cleanResetDays: 7, CancellationToken.None);

            Assert.True(outcome.ShouldEscalate);
            Assert.False(outcome.Snapshot.ScriptSuspected);
            Assert.True(outcome.Snapshot.AntiEvasionSuspected);
            var council = outcome.Snapshot.Council!;
            Assert.True(council.Debated);
            Assert.Equal(7, council.CallsCount);
            Assert.Equal(2, council.FinalEscalateCount);
            Assert.Equal(1, council.FinalDismissCount);
            Assert.False(council.IsUnanimousEscalate);
            Assert.Equal(["MILL-2"], council.ChangedMinds);
            Assert.Equal(2, council.Supplements.Count);

            // R2 与 SOLOMON 均收到同步公开的补充查证卷宗，且幻觉帖子被安全标注为无记录
            Assert.Equal(3, seenR2Inputs.Count);
            Assert.All(seenR2Inputs, txt => Assert.Contains("补充查证卷宗", txt));
            Assert.Contains("本服缓存中无此帖子", solomonInput);
            Assert.Contains("核查对方24h互顶", solomonInput);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task MagiCouncil_RepairsMalformedJsonOnce_AndFallsBackToManualWhenRepairFails()
    {
        var env = await CreateTestEnvAsync();
        try
        {
            var trigger = SeedConversationAndTrigger(env.Cache, env.Now);
            var kantAttempts = 0;

            var repairingClient = new StubAiClient((req, _) =>
            {
                var stage = DetectStage(req.Input);
                if (stage == "KANT-1 R1")
                {
                    kantAttempts++;
                    return Task.FromResult(kantAttempts == 1
                        ? new AiCompletion
                        {
                            Text = "invalid",
                            Structured = null,
                            Usage = new AiUsage { InputTokens = 50, OutputTokens = 10 },
                            Model = "deepseek-flash",
                            FinishReason = AiFinishReason.Completed,
                        }
                        : MakeCompletion("""{"vote":"Dismiss","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"K","statement":"修复成功","challenge":"","evidence_requests":[]}""", 60, 40));
                }

                return Task.FromResult(stage switch
                {
                    "MILL-2 R1" => MakeCompletion("""{"vote":"Dismiss","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"M","statement":"正常","challenge":"","evidence_requests":[]}""", 60, 50),
                    "ARISTOTLE-3 R1" => MakeCompletion("""{"vote":"Dismiss","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"A","statement":"正常","challenge":"","evidence_requests":[]}""", 60, 50),
                    _ => MakeCompletion("""{"decision":"Dismiss","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【正常互动放行】**\n- 正常","minority_response":"一致"}""", 80, 60),
                });
            });

            var triage = new ModerationTriageService(
                env.Logger, env.ConfigLoader, new UnavailableAgentRunner(), env.Cache, env.Ledger, repairingClient, env.ScriptPenalties);

            var repairedOutcome = await triage.EvaluateAsync(trigger, 7, CancellationToken.None);
            Assert.False(repairedOutcome.Snapshot.AiFallback);
            Assert.False(repairedOutcome.ShouldEscalate);
            Assert.Equal(2, kantAttempts);

            var failingClient = new StubAiClient((_, _) => throw new AiTransientException("boom"));
            var failingTriage = new ModerationTriageService(
                env.Logger, env.ConfigLoader, new UnavailableAgentRunner(), env.Cache, env.Ledger, failingClient, env.ScriptPenalties);
            var fallback = await failingTriage.EvaluateAsync(trigger, 7, CancellationToken.None);
            Assert.True(fallback.ShouldEscalate);
            Assert.True(fallback.Snapshot.AiFallback);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task ScriptEscalationTable_CoversAllBoundaries_AndPermanentScriptArchiveIgnoresSevenDayReset()
    {
        var env = await CreateTestEnvAsync();
        try
        {
            var t0 = env.Now;
            UserViolationStatus StatusWith(int streak, params int[] activeTiers) => new()
            {
                ActiveStreakCount = streak,
                RecommendedTier = Math.Min(PunishmentTierTable.MaxTier, streak + 1),
                ActiveRecords = activeTiers.Select((tier, i) => new ViolationRecord
                {
                    RecordId = i + 1,
                    EffectiveTier = tier,
                    ExecutedAt = t0.AddHours(-i),
                }).ToList(),
                RecentRecords = [],
            };

            // 无脚本档案：0/1/2 → 3，3 → 4，4/5 → 6，6+ → 8
            Assert.Equal(3, PunishmentTierTable.ResolveScriptRecommendedTier(StatusWith(0), null));
            Assert.Equal(3, PunishmentTierTable.ResolveScriptRecommendedTier(StatusWith(1, 1), null));
            Assert.Equal(3, PunishmentTierTable.ResolveScriptRecommendedTier(StatusWith(2, 1, 2), null));
            Assert.Equal(4, PunishmentTierTable.ResolveScriptRecommendedTier(StatusWith(3, 1, 2, 3), null));
            Assert.Equal(6, PunishmentTierTable.ResolveScriptRecommendedTier(StatusWith(4, 1, 2, 3, 4), null));
            Assert.Equal(6, PunishmentTierTable.ResolveScriptRecommendedTier(StatusWith(5, 1, 2, 3, 4, 5), null));
            Assert.Equal(8, PunishmentTierTable.ResolveScriptRecommendedTier(StatusWith(6, 1, 2, 3, 4, 5, 6), null));
            Assert.Equal(8, PunishmentTierTable.ResolveScriptRecommendedTier(StatusWith(8, 8), null));

            // 永久脚本档案超过 7 天仍生效（常规 streak=0）
            var sp1 = await env.ScriptPenalties.RecordPenaltyAsync(
                GuildId, SuspectId, caseId: 1, ledgerRecordId: 11, appliedTier: 3,
                ModerationRuleKind.ScriptPatternSuspected, "第一次脚本", StaffActorId, t0.AddDays(-30));
            Assert.Equal(4, PunishmentTierTable.ResolveScriptRecommendedTier(
                StatusWith(0), env.ScriptPenalties.GetUserStatus(GuildId, SuspectId, t0)));

            await env.ScriptPenalties.RecordPenaltyAsync(
                GuildId, SuspectId, caseId: 2, ledgerRecordId: 12, appliedTier: 4,
                ModerationRuleKind.ScriptPatternSuspected, "第二次脚本", StaffActorId, t0.AddDays(-20));
            Assert.Equal(6, PunishmentTierTable.ResolveScriptRecommendedTier(
                StatusWith(0), env.ScriptPenalties.GetUserStatus(GuildId, SuspectId, t0)));

            await env.ScriptPenalties.RecordPenaltyAsync(
                GuildId, SuspectId, caseId: 3, ledgerRecordId: 13, appliedTier: 6,
                ModerationRuleKind.ScriptPatternSuspected, "第三次脚本", StaffActorId, t0.AddDays(-10));
            Assert.Equal(8, PunishmentTierTable.ResolveScriptRecommendedTier(
                StatusWith(0), env.ScriptPenalties.GetUserStatus(GuildId, SuspectId, t0)));

            // 撤销所有脚本记录后回落到第 3 档
            await env.ScriptPenalties.RevokeByRecordIdAsync(GuildId, sp1.RecordId, StaffActorId, "误判", t0);
            await env.ScriptPenalties.RevokeByLedgerRecordIdAsync(GuildId, 12, StaffActorId, "误判", t0);
            await env.ScriptPenalties.RevokeByLedgerRecordIdAsync(GuildId, 13, StaffActorId, "误判", t0);
            Assert.Equal(3, PunishmentTierTable.ResolveScriptRecommendedTier(
                StatusWith(0), env.ScriptPenalties.GetUserStatus(GuildId, SuspectId, t0)));
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task Workflow_AutoNotify_EnforcesUnanimousCouncilAndBlocksScripts_AndScriptApproveWritesAndRevokesArchive()
    {
        var env = await CreateTestEnvAsync(autoNotify: true);
        try
        {
            var trigger = SeedConversationAndTrigger(env.Cache, env.Now);
            var scenario = "split";
            var aiClient = new StubAiClient((req, _) =>
            {
                var stage = DetectStage(req.Input);
                if (scenario == "split")
                {
                    return Task.FromResult(stage switch
                    {
                        "KANT-1 R1" => MakeCompletion("""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"K","statement":"超限","challenge":"","evidence_requests":[]}""", 80, 0),
                        "MILL-2 R1" => MakeCompletion("""{"vote":"Dismiss","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"M","statement":"无碍","challenge":"","evidence_requests":[]}""", 80, 70),
                        "ARISTOTLE-3 R1" => MakeCompletion("""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"A","statement":"提醒","challenge":"","evidence_requests":[]}""", 80, 70),
                        "KANT-1 R2" => MakeCompletion("""{"revised_vote":"Escalate","revised_confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"坚持","revised_one_liner":"K"}""", 100, 80),
                        "MILL-2 R2" => MakeCompletion("""{"revised_vote":"Dismiss","revised_confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"坚持放行","revised_one_liner":"M"}""", 100, 80),
                        "ARISTOTLE-3 R2" => MakeCompletion("""{"revised_vote":"Escalate","revised_confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"坚持提醒","revised_one_liner":"A"}""", 100, 80),
                        _ => MakeCompletion("""{"decision":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【老帖超频】**\n- 2:1 转人工","minority_response":"回应 MILL-2"}""", 120, 90),
                    });
                }

                if (scenario == "unanimous")
                {
                    return Task.FromResult(stage switch
                    {
                        "SOLOMON-0 Final" => MakeCompletion("""{"decision":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【老帖超频】**\n- 3:0 自动提醒","minority_response":"全票一致"}""", 120, 90),
                        _ => MakeCompletion("""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"一致","statement":"超限","challenge":"","evidence_requests":[]}""", 80, 70),
                    });
                }

                // script scenario: AI flags ScriptSuspected=true even if rule wasn't ScriptPatternSuspected
                return Task.FromResult(stage switch
                {
                    "SOLOMON-0 Final" => MakeCompletion("""{"decision":"Escalate","confidence":"High","anti_evasion_suspected":true,"script_suspected":true,"anti_evasion_note":"固定 3.7s 秒删","summary":"**【疑似定时脚本】**\n- 强制人工复核","minority_response":"全票脚本"}""", 120, 90),
                    _ => MakeCompletion("""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":true,"script_suspected":true,"one_liner":"脚本铁证","statement":"秒删","challenge":"","evidence_requests":[]}""", 80, 70),
                });
            });

            var workflow = env.CreateWorkflow(aiClient);

            // 1) 2:1 分歧即使 High 也不得自动执行，必须发待审单
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger, CancellationToken.None));
            var splitCase = env.CaseStore.FindPendingCase(GuildId, SuspectId)!;
            Assert.NotNull(splitCase);
            Assert.Empty(env.Gateway.DmPayloads);
            await workflow.DismissByStaffAsync(splitCase.CaseId, StaffActorId, CancellationToken.None);

            // 2) 3:0 全票 Escalate High 非脚本 → 允许自动提醒第 1 档（使用独立证据避免被 10 分钟同事件合并窗口吞并）
            scenario = "unanimous";
            var trigger2 = trigger with
            {
                DetectedAt = env.Now.AddMinutes(30),
                TriggerMessageId = 1003UL,
                EvidenceMessageIds = [1003UL],
            };
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger2, CancellationToken.None));
            Assert.Null(env.CaseStore.FindPendingCase(GuildId, SuspectId));
            Assert.Single(env.Gateway.DmPayloads);
            Assert.Equal(0, env.ScriptPenalties.GetUserStatus(GuildId, SuspectId).ActiveRecordCount);

            // 3) AI 标 ScriptSuspected=true → 永不自动执行，发管理审批卡并按脚本推荐档位(3级)执行 + 落盘 SP-00001
            scenario = "script";
            var trigger3 = trigger with
            {
                DetectedAt = env.Now.AddMinutes(60),
                TriggerMessageId = 1004UL,
                EvidenceMessageIds = [1004UL],
            };
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger3, CancellationToken.None));
            var scriptCase = env.CaseStore.FindPendingCase(GuildId, SuspectId)!;
            Assert.NotNull(scriptCase);
            Assert.True(scriptCase.IsScriptCase());
            Assert.Single(env.Gateway.DmPayloads); // 未新增自动 DM

            var (accepted, error, executedCase) = await workflow.ApproveRecommendedAsync(scriptCase.CaseId, StaffActorId, CancellationToken.None);
            Assert.True(accepted, error);
            Assert.Equal(3, executedCase!.Execution!.AppliedTier);
            Assert.NotNull(executedCase.Execution.ScriptPenaltyRecordId);
            Assert.Equal(1, env.ScriptPenalties.GetUserStatus(GuildId, SuspectId).ActiveRecordCount);

            // 撤销账本记录后联动软撤销 SP-00001
            var ledgerId = executedCase.Execution.LedgerRecordId!.Value;
            var (revoked, revokeErr, _, note) = await workflow.RevokeRecordAsync(GuildId, ledgerId, StaffActorId, "复核误判", removeTimeout: false, CancellationToken.None);
            Assert.True(revoked, revokeErr);
            Assert.Contains("SP-00001", note);
            Assert.Equal(0, env.ScriptPenalties.GetUserStatus(GuildId, SuspectId).ActiveRecordCount);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task Workflow_AutoNotify_MagiUnanimousMediumAndNonScriptAntiEvasion_ExecutesWhileLowAndSplitBlock()
    {
        var env = await CreateTestEnvAsync(autoNotify: true);
        try
        {
            var trigger = SeedConversationAndTrigger(env.Cache, env.Now);
            var scenario = "split-medium";
            var aiClient = new StubAiClient((req, _) =>
            {
                var stage = DetectStage(req.Input);
                if (scenario == "split-medium")
                {
                    return Task.FromResult(stage switch
                    {
                        "KANT-1 R1" => MakeCompletion("""{"vote":"Escalate","confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"K","statement":"超限","challenge":"","evidence_requests":[]}""", 80, 0),
                        "MILL-2 R1" => MakeCompletion("""{"vote":"Dismiss","confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"M","statement":"无碍","challenge":"","evidence_requests":[]}""", 80, 70),
                        "ARISTOTLE-3 R1" => MakeCompletion("""{"vote":"Escalate","confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"A","statement":"提醒","challenge":"","evidence_requests":[]}""", 80, 70),
                        "KANT-1 R2" => MakeCompletion("""{"revised_vote":"Escalate","revised_confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"坚持","revised_one_liner":"K"}""", 100, 80),
                        "MILL-2 R2" => MakeCompletion("""{"revised_vote":"Dismiss","revised_confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"坚持放行","revised_one_liner":"M"}""", 100, 80),
                        "ARISTOTLE-3 R2" => MakeCompletion("""{"revised_vote":"Escalate","revised_confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"坚持提醒","revised_one_liner":"A"}""", 100, 80),
                        _ => MakeCompletion("""{"decision":"Escalate","confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【老帖超频】**\n- 2:1 Medium 转人工","minority_response":"回应 MILL-2"}""", 120, 90),
                    });
                }

                if (scenario == "unanimous-low")
                {
                    return Task.FromResult(stage switch
                    {
                        "KANT-1 R2" => MakeCompletion("""{"revised_vote":"Escalate","revised_confidence":"Low","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"证据仍偏弱","revised_one_liner":"K"}""", 100, 80),
                        "MILL-2 R2" => MakeCompletion("""{"revised_vote":"Escalate","revised_confidence":"Low","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"证据仍偏弱","revised_one_liner":"M"}""", 100, 80),
                        "ARISTOTLE-3 R2" => MakeCompletion("""{"revised_vote":"Escalate","revised_confidence":"Low","anti_evasion_suspected":false,"script_suspected":false,"changed_mind":false,"rebuttal":"建议人工","revised_one_liner":"A"}""", 100, 80),
                        "SOLOMON-0 Final" => MakeCompletion("""{"decision":"Escalate","confidence":"Low","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【老帖超频】**\n- 3:0 Low 转人工","minority_response":"全票低置信"}""", 120, 90),
                        _ => MakeCompletion("""{"vote":"Escalate","confidence":"Low","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"低置信","statement":"需复核","challenge":"","evidence_requests":[]}""", 80, 70),
                    });
                }

                if (scenario == "unanimous-medium")
                {
                    return Task.FromResult(stage switch
                    {
                        "SOLOMON-0 Final" => MakeCompletion("""{"decision":"Escalate","confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【新帖超频】**\n- 3:0 Medium 自动提醒","minority_response":"全票一致"}""", 120, 90),
                        _ => MakeCompletion("""{"vote":"Escalate","confidence":"Medium","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"一致","statement":"超限","challenge":"","evidence_requests":[]}""", 80, 70),
                    });
                }

                if (scenario == "unanimous-medium-anti-evasion")
                {
                    return Task.FromResult(stage switch
                    {
                        "SOLOMON-0 Final" => MakeCompletion("""{"decision":"Escalate","confidence":"Medium","anti_evasion_suspected":true,"script_suspected":false,"anti_evasion_note":"双向互顶","summary":"**【非OP单帖超频 · 双向互顶】**\n- 非机械秒删，建议第2档温和提醒","minority_response":"全票一致"}""", 120, 90),
                        _ => MakeCompletion("""{"vote":"Escalate","confidence":"Medium","anti_evasion_suspected":true,"script_suspected":false,"one_liner":"双向互顶","statement":"非脚本提醒","challenge":"","evidence_requests":[]}""", 80, 70),
                    });
                }

                // unanimous-medium-script
                return Task.FromResult(stage switch
                {
                    "SOLOMON-0 Final" => MakeCompletion("""{"decision":"Escalate","confidence":"Medium","anti_evasion_suspected":true,"script_suspected":true,"anti_evasion_note":"固定 0.4s 极速秒删","summary":"**【疑似定时脚本】**\n- 强制人工复核","minority_response":"全票脚本"}""", 120, 90),
                    _ => MakeCompletion("""{"vote":"Escalate","confidence":"Medium","anti_evasion_suspected":true,"script_suspected":true,"one_liner":"脚本铁证","statement":"极速秒删","challenge":"","evidence_requests":[]}""", 80, 70),
                });
            });

            var workflow = env.CreateWorkflow(aiClient);

            // 1) 2:1 + Medium → 拦截转人工
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger, CancellationToken.None));
            var splitCase = env.CaseStore.FindPendingCase(GuildId, SuspectId)!;
            Assert.NotNull(splitCase);
            Assert.Empty(env.Gateway.DmPayloads);
            await workflow.DismissByStaffAsync(splitCase.CaseId, StaffActorId, CancellationToken.None);

            // 2) 3:0 + Low → 拦截转人工
            scenario = "unanimous-low";
            var trigger2 = trigger with
            {
                DetectedAt = env.Now.AddMinutes(30),
                TriggerMessageId = 1003UL,
                EvidenceMessageIds = [1003UL],
            };
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger2, CancellationToken.None));
            var lowCase = env.CaseStore.FindPendingCase(GuildId, SuspectId)!;
            Assert.NotNull(lowCase);
            Assert.Empty(env.Gateway.DmPayloads);
            await workflow.DismissByStaffAsync(lowCase.CaseId, StaffActorId, CancellationToken.None);

            // 3) 3:0 + Medium + 非脚本非反规避（对齐 Case 16）→ 自动执行第 1 档
            scenario = "unanimous-medium";
            var trigger3 = trigger with
            {
                DetectedAt = env.Now.AddMinutes(60),
                TriggerMessageId = 1004UL,
                EvidenceMessageIds = [1004UL],
            };
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger3, CancellationToken.None));
            Assert.Null(env.CaseStore.FindPendingCase(GuildId, SuspectId));
            Assert.Single(env.Gateway.DmPayloads);
            var mediumCase = env.CaseStore.GetCase(3)!;
            Assert.Equal(ModerationCaseStatus.Executed, mediumCase.Status);
            Assert.True(mediumCase.Execution!.AutoExecuted);
            Assert.Equal(1, mediumCase.Execution.AppliedTier);
            var mediumAuditCard = env.Gateway.SentCards.Last(c => c.ChannelId == AuditLogChannelId).Component;
            Assert.Contains("MAGI 3:0 · Medium", CollectAllTextDisplays(mediumAuditCard), StringComparison.Ordinal);

            // 4) 3:0 + Medium + 非脚本双向互顶（对齐 Case 19）→ 自动执行第 2 档并保留反规避提示
            scenario = "unanimous-medium-anti-evasion";
            var trigger4 = trigger with
            {
                DetectedAt = env.Now.AddMinutes(90),
                TriggerMessageId = 1005UL,
                EvidenceMessageIds = [1005UL],
            };
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger4, CancellationToken.None));
            Assert.Null(env.CaseStore.FindPendingCase(GuildId, SuspectId));
            Assert.Equal(2, env.Gateway.DmPayloads.Count);
            var antiCase = env.CaseStore.GetCase(4)!;
            Assert.Equal(ModerationCaseStatus.Executed, antiCase.Status);
            Assert.True(antiCase.Execution!.AutoExecuted);
            Assert.Equal(2, antiCase.Execution.AppliedTier);
            var antiAuditText = CollectAllTextDisplays(env.Gateway.SentCards.Last(c => c.ChannelId == AuditLogChannelId).Component);
            Assert.Contains("MAGI 3:0 · Medium", antiAuditText, StringComparison.Ordinal);
            var antiReviewText = CollectAllTextDisplays(env.Gateway.SentCards.Last(c => c.ChannelId == ReviewChannelId).Component);
            Assert.Contains("MAGI 3:0 · Medium", antiReviewText, StringComparison.Ordinal);
            Assert.Contains("疑似反规避", antiReviewText, StringComparison.Ordinal);

            // 5) 3:0 + Medium + ScriptSuspected=true → 强制拦截转人工
            scenario = "unanimous-medium-script";
            var trigger5 = trigger with
            {
                DetectedAt = env.Now.AddMinutes(120),
                TriggerMessageId = 1006UL,
                EvidenceMessageIds = [1006UL],
            };
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger5, CancellationToken.None));
            var scriptCase = env.CaseStore.FindPendingCase(GuildId, SuspectId)!;
            Assert.NotNull(scriptCase);
            Assert.True(scriptCase.IsScriptCase());
            Assert.Equal(2, env.Gateway.DmPayloads.Count);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task Workflow_AiDismiss_SendsShortNoticeToReviewChannel_SkipsWhenSameChannel_AndUpdatesOnReopen()
    {
        var env = await CreateTestEnvAsync();
        try
        {
            var trigger = SeedConversationAndTrigger(env.Cache, env.Now);
            var aiClient = new StubAiClient((req, _) =>
            {
                var stage = DetectStage(req.Input);
                return Task.FromResult(stage == "SOLOMON-0 Final"
                    ? MakeCompletion("""{"decision":"Dismiss","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【正常互动放行】**\n- 聊天插话豁免","minority_response":"一致放行"}""", 100, 80)
                    : MakeCompletion("""{"vote":"Dismiss","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"正常","statement":"互动","challenge":"","evidence_requests":[]}""", 80, 70));
            });

            var workflow = env.CreateWorkflow(aiClient);
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger, CancellationToken.None));

            // 应先后发送：AuditLog 灰卡 + ReviewChannel 极简短卡片
            Assert.Equal(2, env.Gateway.SentCards.Count);
            var auditSend = env.Gateway.SentCards[0];
            var reviewSend = env.Gateway.SentCards[1];
            Assert.Equal(AuditLogChannelId, auditSend.ChannelId);
            Assert.Equal(ReviewChannelId, reviewSend.ChannelId);

            var noticeText = CollectAllTextDisplays(reviewSend.Component);
            Assert.Contains("AI 已驳回触发: 判定为正常互动/误报", noticeText);
            Assert.Contains($"https://discord.com/channels/{GuildId}/{AuditLogChannelId}/{auditSend.MessageId}", noticeText);

            // 捞回后应原地编辑短卡片追加捞回提示
            var dismissedCase = env.CaseStore.GetCase(1)!;
            var (reopened, reopenErr, _) = await workflow.ReopenAiDismissedAsync(dismissedCase.CaseId, StaffActorId, CancellationToken.None);
            Assert.True(reopened, reopenErr);

            var editedNotice = env.Gateway.EditedCards.Single(e => e.ChannelId == ReviewChannelId && e.MessageId == reviewSend.MessageId);
            Assert.Contains($"已由 <@{StaffActorId}> 人工捞回转审", CollectAllTextDisplays(editedNotice.Component));

            // 同频道配置时不得重复发送短卡片
            env.ConfigLoader.TryUpdate(cfg =>
            {
                cfg.GuildConfigs[GuildId].AuditLogChannelId = ReviewChannelId;
            });
            env.Gateway.SentCards.Clear();
            var otherTrigger = trigger with { UserId = PartnerId, TriggerMessageId = 999999UL, DetectedAt = env.Now.AddMinutes(30) };
            Assert.True(await workflow.ProcessTriggerForTestAsync(otherTrigger, CancellationToken.None));
            Assert.Single(env.Gateway.SentCards);
            Assert.Equal(ReviewChannelId, env.Gateway.SentCards[0].ChannelId);
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public void Cards_RenderCouncilSummary_Transcript_ScriptArchive_AndDismissNoticeProperly()
    {
        var now = DateTimeOffset.UtcNow;
        var modCase = new ModerationCase
        {
            CaseId = 88,
            GuildId = GuildId,
            TargetUserId = SuspectId,
            TargetDisplayName = "ScriptUser",
            IsOpViolation = true,
            Source = ModerationCaseSource.AutoDetected,
            Status = ModerationCaseStatus.PendingReview,
            CreatedAt = now,
            LastUpdatedAt = now,
            AuditLogChannelId = AuditLogChannelId,
            AuditLogMessageId = 555666UL,
            TriggeredRules = [ModerationRuleKind.OpOldThreadCooldown],
            TriggerSummary = "老帖短间隔",
            InvolvedThreadIds = [ThreadId],
            Triage = new TriageSnapshot
            {
                Decision = TriageDecision.Escalate,
                Confidence = TriageConfidence.High,
                Summary = "**【疑似定时脚本】**\n- 固定 3.7s 秒删",
                AntiEvasionSuspected = true,
                ScriptSuspected = true,
                AntiEvasionNote = "47/48 集中 3.7s±1s",
                Council = new CouncilTranscript
                {
                    Debated = true,
                    FinalEscalateCount = 3,
                    FinalDismissCount = 0,
                    ChangedMinds = ["ARISTOTLE-3"],
                    CallsCount = 7,
                    CacheHitPercent = 86.5,
                    WallMilliseconds = 4200,
                    MinorityResponse = "已核实固定秒删",
                    Supplements =
                    [
                        new CouncilSupplementItem
                        {
                            RequestedBy = "KANT-1",
                            Tool = "get_user_recent_messages",
                            TargetId = PartnerId.ToString(),
                            Reason = "核查互顶",
                            RowCount = 5,
                        },
                    ],
                    Members =
                    [
                        new CouncilMemberOpinion { Role = "KANT-1", Vote = TriageDecision.Escalate, Confidence = TriageConfidence.High, ScriptSuspected = true, OneLiner = "固定秒删铁证", Statement = "K陈述", Challenge = "K质询", Rebuttal = "K反驳" },
                        new CouncilMemberOpinion { Role = "MILL-2", Vote = TriageDecision.Escalate, Confidence = TriageConfidence.Medium, ScriptSuspected = true, OneLiner = "生态受损需纠偏", Statement = "M陈述", Rebuttal = "M反驳" },
                        new CouncilMemberOpinion { Role = "ARISTOTLE-3", Vote = TriageDecision.Dismiss, Confidence = TriageConfidence.Medium, RevisedVote = TriageDecision.Escalate, RevisedConfidence = TriageConfidence.High, ChangedMind = true, OneLiner = "初看有互动", RevisedOneLiner = "秒删铁证改票", Statement = "A陈述", Rebuttal = "A改票" },
                    ],
                },
                CompletedAt = now,
            },
        };

        var scriptStatus = new ScriptPenaltyStatus
        {
            ActiveRecordCount = 1,
            MaxEffectiveTier = 3,
            LastEffectiveTier = 3,
            LastPenaltyAt = now.AddDays(-20),
            ActiveRecords =
            [
                new ScriptPenaltyRecord
                {
                    RecordId = 1,
                    CaseId = 12,
                    LedgerRecordId = 5,
                    GuildId = GuildId,
                    UserId = SuspectId,
                    ExecutedAt = now.AddDays(-20),
                    AppliedTier = 3,
                    PrimaryRule = ModerationRuleKind.ScriptPatternSuspected,
                    Reason = "首次脚本",
                    ActorId = StaffActorId,
                },
            ],
            RecentRecords =
            [
                new ScriptPenaltyRecord
                {
                    RecordId = 1,
                    CaseId = 12,
                    LedgerRecordId = 5,
                    GuildId = GuildId,
                    UserId = SuspectId,
                    ExecutedAt = now.AddDays(-20),
                    AppliedTier = 3,
                    PrimaryRule = ModerationRuleKind.ScriptPatternSuspected,
                    Reason = "首次脚本",
                    ActorId = StaffActorId,
                },
            ],
        };

        var emptyLedger = new UserViolationStatus { ActiveStreakCount = 0, RecommendedTier = 1, ActiveRecords = [], RecentRecords = [] };
        var reviewCard = ModerationCardBuilder.BuildReviewCard(modCase, emptyLedger, scriptStatus);
        var reviewText = CollectAllTextDisplays(reviewCard);
        Assert.Contains("MAGI 合议 · 3:0", reviewText);
        Assert.Contains("KANT-1", reviewText);
        Assert.Contains("秒删铁证改票", reviewText);
        Assert.Contains("脚本跳级 **第 4 档**", reviewText);

        var reviewButtons = CollectButtons(reviewCard);
        Assert.Contains(reviewButtons, b => b.Label == "按建议执行（脚本第 4 档）");
        Assert.Contains(reviewButtons, b => b.CustomId.StartsWith("mod:council:88", StringComparison.Ordinal));

        var transcriptText = CollectAllTextDisplays(ModerationCardBuilder.BuildCouncilTranscriptCard(modCase));
        Assert.Contains("补充查证", transcriptText);
        Assert.Contains("【改票】", transcriptText);
        Assert.Contains("86.5%", transcriptText);

        var queryText = CollectAllTextDisplays(ModerationCardBuilder.BuildUserQueryCard("G", SuspectId, emptyLedger, 7, scriptStatus));
        Assert.Contains("脚本处罚档案（永久记录", queryText);
        Assert.Contains("SP-00001", queryText);
        Assert.Contains("再犯脚本建议第 4 档", queryText);
    }

    [Fact]
    public async Task ScriptDetection_NeverDismissed_EvenWhenModelReturnsDismiss()
    {
        var env = await CreateTestEnvAsync();
        try
        {
            var baseTrigger = SeedConversationAndTrigger(env.Cache, env.Now);
            var modelScriptFlag = false;
            var aiClient = new StubAiClient((req, _) =>
            {
                var stage = DetectStage(req.Input);
                var scriptFlag = modelScriptFlag ? "true" : "false";
                return Task.FromResult(stage == "SOLOMON-0 Final"
                    ? MakeCompletion($$"""{"decision":"Dismiss","confidence":"High","anti_evasion_suspected":{{scriptFlag}},"script_suspected":{{scriptFlag}},"anti_evasion_note":null,"summary":"**【误报判断】**\n- 模型误判放行","minority_response":"一致放行"}""", 100, 80)
                    : MakeCompletion($$"""{"vote":"Dismiss","confidence":"High","anti_evasion_suspected":{{scriptFlag}},"script_suspected":{{scriptFlag}},"one_liner":"误判","statement":"正常","challenge":"","evidence_requests":[]}""", 80, 70));
            });

            var workflow = env.CreateWorkflow(aiClient);

            // 1) 规则命中 ScriptPatternSuspected，即使模型返回 Dismiss + High + script_suspected=false 仍强制转审，但不强推脚本跳级
            var ruleScriptTrigger = baseTrigger with
            {
                MatchedRules = [ModerationRuleKind.ScriptPatternSuspected],
                Summary = "连续 5 次高度等距顶帖",
            };
            Assert.True(await workflow.ProcessTriggerForTestAsync(ruleScriptTrigger, CancellationToken.None));

            var case1 = env.CaseStore.FindPendingCase(GuildId, SuspectId);
            Assert.NotNull(case1);
            Assert.Equal(ModerationCaseStatus.PendingReview, case1.Status);
            Assert.False(case1.IsScriptCase());

            var reviewCard1 = env.Gateway.SentCards.First(s => s.ChannelId == ReviewChannelId).Component;
            Assert.Contains("规则疑脚本强制复核（AI 未认定脚本）", CollectAllTextDisplays(reviewCard1));
            Assert.DoesNotContain(CollectButtons(reviewCard1), b => b.Label == "按建议执行（脚本第 3 档）");
            Assert.Contains(CollectButtons(reviewCard1), b => b.Label == "按建议执行（第 1 档）");

            await workflow.DismissByStaffAsync(case1.CaseId, StaffActorId, CancellationToken.None);

            // 2) 非脚本规则触发，但模型标 script_suspected=true 同时返回 Dismiss + High，同样强制转审且走脚本第 3 档
            modelScriptFlag = true;
            var modelFlagTrigger = baseTrigger with
            {
                DetectedAt = env.Now.AddMinutes(30),
                TriggerMessageId = 1003UL,
                EvidenceMessageIds = [1003UL],
            };
            env.Gateway.SentCards.Clear();
            Assert.True(await workflow.ProcessTriggerForTestAsync(modelFlagTrigger, CancellationToken.None));

            var case2 = env.CaseStore.FindPendingCase(GuildId, SuspectId);
            Assert.NotNull(case2);
            Assert.Equal(ModerationCaseStatus.PendingReview, case2.Status);
            Assert.True(case2.IsScriptCase());

            var reviewCard2 = env.Gateway.SentCards.First(s => s.ChannelId == ReviewChannelId).Component;
            Assert.Contains("疑似脚本强制转审", CollectAllTextDisplays(reviewCard2));
            Assert.Contains(CollectButtons(reviewCard2), b => b.Label == "按建议执行（脚本第 3 档）");
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    [Fact]
    public async Task IsScriptCase_FollowsAiVerdictWhenSucceeded_AndFallsBackToRuleOnAiFallback()
    {
        var env = await CreateTestEnvAsync();
        try
        {
            var baseTrigger = SeedConversationAndTrigger(env.Cache, env.Now);
            var trigger = baseTrigger with
            {
                MatchedRules = [ModerationRuleKind.OpNewThreadFreq, ModerationRuleKind.ScriptPatternSuspected],
                Summary = "OP 新帖超频；规则疑脚本",
            };

            // 1) AI 成功研判 Escalate + script_suspected=false：不跳级、不记永久脚本档案
            var nonScriptAi = new StubAiClient((req, _) =>
            {
                var stage = DetectStage(req.Input);
                return Task.FromResult(stage == "SOLOMON-0 Final"
                    ? MakeCompletion("""{"decision":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"anti_evasion_note":null,"summary":"**【新帖单帖超频】**\n- 非脚本，仅人类手速删消息","minority_response":"一致立案"}""", 100, 80)
                    : MakeCompletion("""{"vote":"Escalate","confidence":"High","anti_evasion_suspected":false,"script_suspected":false,"one_liner":"常规超频","statement":"非脚本","challenge":"","evidence_requests":[]}""", 80, 70));
            });

            var workflow = env.CreateWorkflow(nonScriptAi);
            Assert.True(await workflow.ProcessTriggerForTestAsync(trigger, CancellationToken.None));
            var modCase = env.CaseStore.FindPendingCase(GuildId, SuspectId)!;
            Assert.False(modCase.IsScriptCase());

            var (ok, err, executed) = await workflow.ApproveRecommendedAsync(modCase.CaseId, StaffActorId, CancellationToken.None);
            Assert.True(ok, err);
            Assert.Equal(1, executed!.Execution!.AppliedTier);
            Assert.Null(executed.Execution.ScriptPenaltyRecordId);
            Assert.Equal(0, env.ScriptPenalties.GetUserStatus(GuildId, SuspectId).ActiveRecordCount);

            // 2) AI 降级（AiFallback=true）+ 规则命中 ScriptPatternSuspected：IsScriptCase() 回落为 true
            var fallbackCase = new ModerationCase
            {
                CaseId = 999,
                GuildId = GuildId,
                TargetUserId = SuspectId,
                TriggeredRules = [ModerationRuleKind.ScriptPatternSuspected],
                Triage = new TriageSnapshot
                {
                    AiFallback = true,
                    ScriptSuspected = false,
                },
            };
            Assert.True(fallbackCase.IsScriptCase());
        }
        finally
        {
            await env.DisposeAsync();
        }
    }

    private static string DetectStage(string input)
    {
        if (input.Contains("## 终审指令：你是【SOLOMON-0】", StringComparison.Ordinal))
        {
            return "SOLOMON-0 Final";
        }

        if (input.Contains("## 第二轮交锋指令：你仍是【KANT-1】", StringComparison.Ordinal))
        {
            return "KANT-1 R2";
        }

        if (input.Contains("## 第二轮交锋指令：你仍是【MILL-2】", StringComparison.Ordinal))
        {
            return "MILL-2 R2";
        }

        if (input.Contains("## 第二轮交锋指令：你仍是【ARISTOTLE-3】", StringComparison.Ordinal))
        {
            return "ARISTOTLE-3 R2";
        }

        if (input.Contains("## 当前节点指令：你是【KANT-1】", StringComparison.Ordinal))
        {
            return "KANT-1 R1";
        }

        if (input.Contains("## 当前节点指令：你是【MILL-2】", StringComparison.Ordinal))
        {
            return "MILL-2 R1";
        }

        if (input.Contains("## 当前节点指令：你是【ARISTOTLE-3】", StringComparison.Ordinal))
        {
            return "ARISTOTLE-3 R1";
        }

        throw new InvalidOperationException("Unrecognized MAGI stage prompt");
    }

    private static AiCompletion MakeCompletion(string json, int inputTokens, int cachedTokens) => new()
    {
        Text = json,
        Structured = JsonDocument.Parse(json).RootElement.Clone(),
        Usage = new AiUsage
        {
            InputTokens = inputTokens,
            CachedInputTokens = cachedTokens,
            OutputTokens = 40,
            ReasoningTokens = 10,
        },
        Model = "deepseek-flash",
        FinishReason = AiFinishReason.Completed,
    };

    private static DetectionTrigger SeedConversationAndTrigger(ForumMessageCache cache, DateTimeOffset now)
    {
        var meta = new CachedThreadMeta
        {
            ThreadId = ThreadId,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ForumName = "测试区",
            Title = "测试老帖",
            OwnerId = SuspectId,
            CreatedAt = now.AddDays(-60),
            UpdatedAt = now,
        };
        var partnerMeta = new CachedThreadMeta
        {
            ThreadId = PartnerThreadId,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ForumName = "测试区",
            Title = "搭档帖子",
            OwnerId = PartnerId,
            CreatedAt = now.AddDays(-40),
            UpdatedAt = now,
        };

        cache.RecordMessage(new CachedForumMessage
        {
            MessageId = 1001UL,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = ThreadId,
            AuthorId = SuspectId,
            AuthorDisplayName = "Suspect",
            CreatedAt = now.AddMinutes(-30),
            Content = "顶",
            IsLowInformation = true,
        }, meta, new RuleThresholds());

        cache.RecordMessage(new CachedForumMessage
        {
            MessageId = 1002UL,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = ThreadId,
            AuthorId = SuspectId,
            AuthorDisplayName = "Suspect",
            CreatedAt = now,
            Content = "dd",
            IsLowInformation = true,
        }, meta, new RuleThresholds());

        cache.RecordMessage(new CachedForumMessage
        {
            MessageId = 2001UL,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = PartnerThreadId,
            AuthorId = PartnerId,
            AuthorDisplayName = "Partner",
            CreatedAt = now.AddMinutes(-10),
            Content = "吃",
            IsLowInformation = true,
        }, partnerMeta, new RuleThresholds());

        return new DetectionTrigger
        {
            GuildId = GuildId,
            UserId = SuspectId,
            UserDisplayName = "Suspect",
            IsOpViolation = true,
            MatchedRules = [ModerationRuleKind.OpOldThreadCooldown],
            InvolvedThreadIds = [ThreadId],
            EvidenceMessageIds = [1001UL, 1002UL],
            TriggerThreadId = ThreadId,
            TriggerMessageId = 1002UL,
            DetectedAt = now,
            Summary = "老帖 30 分钟内重复自顶",
        };
    }

    private static async Task<TestEnv> CreateTestEnvAsync(bool autoNotify = false)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"magi-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var logger = new LoggerBuilder().SetLoggerName($"MagiTest-{Guid.NewGuid():N}").Build();
        var cfgPath = Path.Combine(dir, "appsettings.json");
        var cfg = new ModerationConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [StaffActorId],
                PrimaryMaintainerId = StaffActorId,
                LogChannelId = 0,
            },
            AiConfig = new AiConfig { Enabled = true, DefaultModel = "deepseek-flash", ReasoningEffort = "Low" },
            GuildConfigs = new Dictionary<ulong, GuildConfig>
            {
                [GuildId] = new()
                {
                    Mode = ModerationMode.Active,
                    TriageMode = TriageMode.MagiCouncil,
                    AutoNotify = autoNotify,
                    MonitorForumChannelIds = [ForumId],
                    StaffRoleIds = [80001UL],
                    ReviewChannelId = ReviewChannelId,
                    AuditLogChannelId = AuditLogChannelId,
                    PublicityChannelId = PublicityChannelId,
                },
            },
        };
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        var configLoader = new ConfigLoader<ModerationConfig>(logger, cfgPath);

        var ledgerStore = new DocumentStore<ViolationLedgerDocument>("MagiLedger", ModerationJsonContext.Relaxed.ViolationLedgerDocument, ex => logger.Error(ex, "ledger"), true, dir);
        var scriptStore = new DocumentStore<ScriptPenaltyDocument>("MagiScript", ModerationJsonContext.Relaxed.ScriptPenaltyDocument, ex => logger.Error(ex, "script"), true, dir);

        var cache = new ForumMessageCache(logger, dir, "MagiMsg.json", TimeSpan.FromMinutes(30));
        var ledger = new ViolationLedgerService(logger, ledgerStore);
        var scriptPenalties = new ScriptPenaltyService(logger, scriptStore);
        var caseStore = new ModerationCaseStore(logger, new ModerationCaseLocalData(logger, Path.Combine(dir, "cases")));
        var gateway = new RecordingGateway();
        await Task.CompletedTask;
        return new TestEnv(dir, logger, configLoader, ledgerStore, scriptStore, cache, ledger, scriptPenalties, caseStore, gateway, DateTimeOffset.UtcNow);
    }

    private sealed class TestEnv(
        string dir,
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        DocumentStore<ViolationLedgerDocument> ledgerStore,
        DocumentStore<ScriptPenaltyDocument> scriptStore,
        ForumMessageCache cache,
        ViolationLedgerService ledger,
        ScriptPenaltyService scriptPenalties,
        ModerationCaseStore caseStore,
        RecordingGateway gateway,
        DateTimeOffset now) : IAsyncDisposable
    {
        public ILogger Logger => logger;
        public ConfigLoader<ModerationConfig> ConfigLoader => configLoader;
        public ForumMessageCache Cache => cache;
        public ViolationLedgerService Ledger => ledger;
        public ScriptPenaltyService ScriptPenalties => scriptPenalties;
        public ModerationCaseStore CaseStore => caseStore;
        public RecordingGateway Gateway => gateway;
        public DateTimeOffset Now => now;

        public ModerationWorkflowService CreateWorkflow(IAiClient aiClient)
        {
            var triage = new ModerationTriageService(logger, configLoader, new UnavailableAgentRunner(), cache, ledger, aiClient, scriptPenalties);
            var executor = new EnforcementExecutor(logger, caseStore, ledger, new NoOpArchiveRpc(), gateway, scriptPenalties);
            var ruleEngine = new RuleDetectionEngine(cache);
            var deleteTracker = new MessageDeleteTracker(logger, cache, ruleEngine, new NoOpDeleteAuditor());
            return new ModerationWorkflowService(logger, configLoader, cache, ruleEngine, deleteTracker, triage, ledger, caseStore, executor, gateway, scriptPenalties);
        }

        public async ValueTask DisposeAsync()
        {
            await cache.DisposeAsync();
            await ledger.DisposeAsync();
            await scriptPenalties.DisposeAsync();
            await ledgerStore.DisposeAsync();
            await scriptStore.DisposeAsync();
            if (logger is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class StubAiClient(Func<AiCompletionRequest, CancellationToken, Task<AiCompletion>> handler) : IAiClient
    {
        public bool IsAvailable => true;
        public Task<AiCompletion> CompleteAsync(AiCompletionRequest request, CancellationToken cancellationToken = default) =>
            handler(request, cancellationToken);
    }

    private sealed class UnavailableAgentRunner : IAiAgentRunner
    {
        public bool IsAvailable => false;
        public Task<AiAgentResult<T>> RunAsync<T>(AiAgentRequest request, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> outputTypeInfo, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class NoOpArchiveRpc : IArchiveRpcClient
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

    private sealed class NoOpDeleteAuditor : IMessageDeleteAuditor
    {
        public Task<DeleteActorKind> ResolveDeleteActorAsync(ulong guildId, ulong threadId, ulong authorId, DateTimeOffset deletedAt, CancellationToken cancellationToken) =>
            Task.FromResult(DeleteActorKind.Unknown);
    }

    private sealed class RecordingGateway : IDiscordEnforcementGateway
    {
        private ulong _nextMsgId = 500000UL;
        public List<(ulong ChannelId, ulong MessageId, MessageComponent Component)> SentCards { get; } = [];
        public List<(ulong ChannelId, ulong MessageId, MessageComponent Component)> EditedCards { get; } = [];
        public List<DmReminderPayload> DmPayloads { get; } = [];

        public Task<ulong> FetchThreadOwnerIdAsync(ulong threadId, CancellationToken cancellationToken) => Task.FromResult(0UL);

        public Task<(ulong MessageId, string? Error)> SendCardAsync(ulong channelId, MessageComponent component, CancellationToken cancellationToken)
        {
            var id = _nextMsgId++;
            SentCards.Add((channelId, id, component));
            return Task.FromResult((id, (string?)null));
        }

        public Task<bool> EditCardAsync(ulong channelId, ulong messageId, MessageComponent card, CancellationToken cancellationToken)
        {
            EditedCards.Add((channelId, messageId, card));
            return Task.FromResult(true);
        }

        public Task<(bool Sent, string? Error)> SendDmReminderAsync(DmReminderPayload payload, CancellationToken cancellationToken)
        {
            DmPayloads.Add(payload);
            return Task.FromResult((true, (string?)null));
        }

        public Task<(bool Success, string? Error)> ApplyTimeoutAsync(ulong guildId, ulong userId, TimeSpan duration, string reason, CancellationToken cancellationToken) =>
            Task.FromResult((true, (string?)null));

        public Task<(bool Success, string? Error)> RemoveTimeoutAsync(ulong guildId, ulong userId, string reason, CancellationToken cancellationToken) =>
            Task.FromResult((true, (string?)null));

        public Task<(ulong MessageId, string? Error)> SendPublicityAsync(ulong channelId, PublicityPayload payload, CancellationToken cancellationToken) =>
            Task.FromResult((_nextMsgId++, (string?)null));
    }

    private static string CollectAllTextDisplays(MessageComponent component)
    {
        var texts = new List<string>();
        WalkText(component.Components, texts);
        return string.Join("\n", texts);
    }

    private static void WalkText(IEnumerable<IMessageComponent> items, List<string> sink)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case TextDisplayComponent td:
                    sink.Add(td.Content);
                    break;
                case ContainerComponent c:
                    WalkText(c.Components, sink);
                    break;
                case SectionComponent s:
                    WalkText(s.Components, sink);
                    break;
                case ActionRowComponent r:
                    WalkText(r.Components, sink);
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

    private static void WalkButtons(IEnumerable<IMessageComponent> items, List<ButtonComponent> sink)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case ButtonComponent b:
                    sink.Add(b);
                    break;
                case ContainerComponent c:
                    WalkButtons(c.Components, sink);
                    break;
                case ActionRowComponent r:
                    WalkButtons(r.Components, sink);
                    break;
            }
        }
    }
}
