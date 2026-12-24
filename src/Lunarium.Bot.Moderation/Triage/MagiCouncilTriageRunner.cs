using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Lunarium.Bot.AI;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Triage;

/// <summary>
/// MAGI 合议庭预审协调器：
/// <list type="number">
/// <item>统一使用恒定 <see cref="MagiCouncilPrompts.SharedInstructions"/> 与 <see cref="AiOutputFormat.JsonObject"/> 保持全程单前缀 KV Cache 命中；</item>
/// <item>R1 采用 1→2 预热并发（先发 <c>KANT-1</c> 预热卷宗缓存，再并行盲审 <c>MILL-2</c> 与 <c>ARISTOTLE-3</c>）；</item>
/// <item>执行方案 B 声明式补证，仅在投票/反规避/脚本分歧、Low 置信度或存在补证时进入 1 轮 R2 交锋；</item>
/// <item>由 <c>SOLOMON-0</c> 中立终审收口，产出标准 <see cref="TriageOutcome"/> 与完整 <see cref="CouncilTranscript"/>。</item>
/// </list>
/// </summary>
internal sealed class MagiCouncilTriageRunner
{
    private const int DefaultMaxOutputTokens = 16_384;

    private readonly ILogger _logger;
    private readonly IAiClient _aiClient;
    private readonly ForumMessageCache _cache;
    private readonly ViolationLedgerService _ledger;
    private readonly ScriptPenaltyService? _scriptPenalties;

    public MagiCouncilTriageRunner(
        ILogger logger,
        IAiClient aiClient,
        ForumMessageCache cache,
        ViolationLedgerService ledger,
        ScriptPenaltyService? scriptPenalties)
    {
        _logger = logger.ForContext("Triage.MagiCouncilTriageRunner");
        _aiClient = aiClient;
        _cache = cache;
        _ledger = ledger;
        _scriptPenalties = scriptPenalties;
    }

    public async Task<TriageOutcome> RunAsync(
        DetectionTrigger trigger,
        AiConfig aiConfig,
        int cleanResetDays,
        DateTimeOffset? snapshotCutoff,
        int newThreadMaxAgeDays,
        int burstMergeMinutes,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var model = string.IsNullOrWhiteSpace(aiConfig.DefaultModel) ? "deepseek-flash" : aiConfig.DefaultModel.Trim();
        var effort = aiConfig.ParseReasoningEffort();

        var totalInput = 0;
        var totalCached = 0;
        var totalOutput = 0;
        var totalReasoning = 0;
        var callsCount = 0;

        void AddUsage(AiUsage usage)
        {
            callsCount++;
            totalInput += usage.InputTokens;
            totalCached += usage.CachedInputTokens;
            totalOutput += usage.OutputTokens;
            totalReasoning += usage.ReasoningTokens;
        }

        // 0. 构建确定性案件卷宗（含触发点 ±5 上下文预装）
        var dossier = MagiDossierBuilder.BuildDossier(
            trigger,
            cleanResetDays,
            _cache,
            _ledger,
            _scriptPenalties,
            snapshotCutoff,
            newThreadMaxAgeDays,
            burstMergeMinutes);

        // 1a. R1 预热：先发 KANT-1 命中并写入共享 KV Cache 前缀
        var (kantR1, kantR1Usage) = await CallStageAsync(
            model,
            effort,
            dossier + "\n\n" + MagiCouncilPrompts.GetMemberR1Directive(MagiCouncilPrompts.RoleKant),
            ModerationJsonContext.Relaxed.MagiMemberR1Output,
            "KANT-1 R1",
            cancellationToken);
        AddUsage(kantR1Usage);

        // 1b. R1 并发盲审：MILL-2 与 ARISTOTLE-3 并行（互相不可见，且均命中 KANT-1 预热的卷宗前缀）
        var millTask = CallStageAsync(
            model,
            effort,
            dossier + "\n\n" + MagiCouncilPrompts.GetMemberR1Directive(MagiCouncilPrompts.RoleMill),
            ModerationJsonContext.Relaxed.MagiMemberR1Output,
            "MILL-2 R1",
            cancellationToken);
        var aristotleTask = CallStageAsync(
            model,
            effort,
            dossier + "\n\n" + MagiCouncilPrompts.GetMemberR1Directive(MagiCouncilPrompts.RoleAristotle),
            ModerationJsonContext.Relaxed.MagiMemberR1Output,
            "ARISTOTLE-3 R1",
            cancellationToken);

        await Task.WhenAll(millTask, aristotleTask);
        var (millR1, millR1Usage) = millTask.Result;
        var (aristotleR1, aristotleR1Usage) = aristotleTask.Result;
        AddUsage(millR1Usage);
        AddUsage(aristotleR1Usage);

        var r1ByRole = new Dictionary<string, MagiMemberR1Output>(StringComparer.Ordinal)
        {
            [MagiCouncilPrompts.RoleKant] = kantR1,
            [MagiCouncilPrompts.RoleMill] = millR1,
            [MagiCouncilPrompts.RoleAristotle] = aristotleR1,
        };

        var members = MagiCouncilPrompts.MemberRoles
            .Select(role =>
            {
                var r1 = r1ByRole[role];
                return new CouncilMemberOpinion
                {
                    Role = role,
                    Vote = r1.Vote,
                    Confidence = r1.Confidence,
                    AntiEvasionSuspected = r1.AntiEvasionSuspected,
                    ScriptSuspected = r1.ScriptSuspected,
                    OneLiner = TriageTextSanitizer.ToPlainText(r1.OneLiner, 100),
                    Statement = TriageTextSanitizer.ToPlainText(r1.Statement, 400),
                    Challenge = TriageTextSanitizer.ToPlainText(r1.Challenge ?? string.Empty, 240),
                };
            })
            .ToList();

        // 2. 执行 R1 声明式补证（去重 + 本服白名单校验 + 最多 4 项）
        var requestsByRole = r1ByRole.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MagiEvidenceRequest>)(kv.Value.EvidenceRequests ?? []),
            StringComparer.Ordinal);
        var (supplementText, supplements) = MagiDossierBuilder.FulfillEvidenceRequests(
            trigger, requestsByRole, _cache, snapshotCutoff);

        var r1Block = BuildR1TranscriptBlock(members);

        // 3. 条件交锋门控：投票分歧 / 反规避分歧 / 脚本分歧 / Low 置信度 / 存在有效补证
        var voteSplit = members.Select(m => m.Vote).Distinct().Count() > 1;
        var antiSplit = members.Select(m => m.AntiEvasionSuspected).Distinct().Count() > 1;
        var scriptSplit = members.Select(m => m.ScriptSuspected).Distinct().Count() > 1;
        var anyLowConfidence = members.Any(m => m.Confidence == TriageConfidence.Low);
        var needDebate = voteSplit || antiSplit || scriptSplit || anyLowConfidence || supplements.Count > 0;

        var r2Block = string.Empty;
        if (needDebate)
        {
            var r2Prefix = new StringBuilder(dossier.Length + r1Block.Length + supplementText.Length + 64);
            r2Prefix.Append(dossier);
            r2Prefix.Append("\n\n").Append(r1Block);
            if (!string.IsNullOrEmpty(supplementText))
            {
                r2Prefix.Append("\n\n").Append(supplementText);
            }

            var sharedR2Input = r2Prefix.ToString();
            var r2Tasks = MagiCouncilPrompts.MemberRoles
                .Select(role => CallStageAsync(
                    model,
                    effort,
                    sharedR2Input + "\n\n" + MagiCouncilPrompts.GetMemberR2Directive(role),
                    ModerationJsonContext.Relaxed.MagiMemberR2Output,
                    $"{role} R2",
                    cancellationToken))
                .ToArray();

            var r2Results = await Task.WhenAll(r2Tasks);
            for (var i = 0; i < members.Count; i++)
            {
                var (r2, r2Usage) = r2Results[i];
                AddUsage(r2Usage);

                var member = members[i];
                member.RevisedVote = r2.RevisedVote;
                member.RevisedConfidence = r2.RevisedConfidence;
                member.RevisedAntiEvasionSuspected = r2.AntiEvasionSuspected;
                member.RevisedScriptSuspected = r2.ScriptSuspected;
                member.ChangedMind = r2.ChangedMind || r2.RevisedVote != member.Vote;
                member.Rebuttal = TriageTextSanitizer.ToPlainText(r2.Rebuttal, 260);
                member.RevisedOneLiner = TriageTextSanitizer.ToPlainText(r2.RevisedOneLiner, 100);
            }

            r2Block = BuildR2TranscriptBlock(members);
        }

        // 4. SOLOMON-0 终审收口
        var solomonInput = new StringBuilder(dossier.Length + r1Block.Length + supplementText.Length + r2Block.Length + 128);
        solomonInput.Append(dossier);
        solomonInput.Append("\n\n").Append(r1Block);
        if (!string.IsNullOrEmpty(supplementText))
        {
            solomonInput.Append("\n\n").Append(supplementText);
        }

        if (!string.IsNullOrEmpty(r2Block))
        {
            solomonInput.Append("\n\n").Append(r2Block);
        }

        solomonInput.Append("\n\n").Append(MagiCouncilPrompts.SolomonDirective);

        var (solomon, solomonUsage) = await CallStageAsync(
            model,
            effort,
            solomonInput.ToString(),
            ModerationJsonContext.Relaxed.MagiSolomonOutput,
            "SOLOMON-0 Final",
            cancellationToken);
        AddUsage(solomonUsage);

        stopwatch.Stop();

        var finalEscalateCount = members.Count(m => m.EffectiveVote == TriageDecision.Escalate);
        var finalDismissCount = members.Count - finalEscalateCount;
        var changedMinds = members.Where(m => m.ChangedMind).Select(m => m.Role).ToList();
        var cacheHitPercent = totalInput > 0 ? Math.Round(100.0 * totalCached / totalInput, 1) : 0.0;

        var isScriptDetected = trigger.MatchedRules.Contains(ModerationRuleKind.ScriptPatternSuspected)
                               || solomon.ScriptSuspected;
        var escalatedByLowConfidence = solomon.Decision == TriageDecision.Dismiss
                                       && solomon.Confidence == TriageConfidence.Low;
        var shouldEscalate = solomon.Decision == TriageDecision.Escalate
                             || escalatedByLowConfidence
                             || isScriptDetected;

        var transcript = new CouncilTranscript
        {
            ModeLabel = "MAGI",
            Debated = needDebate,
            FinalEscalateCount = finalEscalateCount,
            FinalDismissCount = finalDismissCount,
            ChangedMinds = changedMinds,
            Members = members,
            Supplements = supplements,
            MinorityResponse = TriageTextSanitizer.ToPlainText(solomon.MinorityResponse ?? string.Empty, 380),
            WallMilliseconds = stopwatch.ElapsedMilliseconds,
            CallsCount = callsCount,
            CacheHitPercent = cacheHitPercent,
        };

        var traceSummary = needDebate
            ? $"MAGI 合议（{finalEscalateCount}:{finalDismissCount}，经交锋，调用 {callsCount} 次，补证 {supplements.Count} 项，缓存 {cacheHitPercent:0.0}%）"
            : $"MAGI 合议（{finalEscalateCount}:{finalDismissCount}，快路径，调用 {callsCount} 次，缓存 {cacheHitPercent:0.0}%）";
        var tokenSummary = $"in={totalInput}(cache={totalCached}, {cacheHitPercent:0.0}%), out={totalOutput}, think={totalReasoning}";

        var snapshot = new TriageSnapshot
        {
            Decision = solomon.Decision,
            Confidence = solomon.Confidence,
            Summary = string.IsNullOrWhiteSpace(solomon.Summary)
                ? TriageTextSanitizer.NormalizeSummary(trigger.Summary)
                : TriageTextSanitizer.NormalizeSummary(solomon.Summary),
            AntiEvasionSuspected = solomon.AntiEvasionSuspected || solomon.ScriptSuspected,
            AntiEvasionNote = (solomon.AntiEvasionSuspected || solomon.ScriptSuspected) && !string.IsNullOrWhiteSpace(solomon.AntiEvasionNote)
                ? TriageTextSanitizer.ToPlainText(solomon.AntiEvasionNote, TriageTextSanitizer.AntiEvasionNoteMaxLength)
                : null,
            ScriptSuspected = solomon.ScriptSuspected,
            Council = transcript,
            AiFallback = false,
            EscalatedDueToLowConfidence = escalatedByLowConfidence,
            TurnsUsed = needDebate ? 3 : 2,
            ToolTraceSummary = traceSummary,
            TokenSummary = tokenSummary,
            CompletedAt = DateTimeOffset.UtcNow,
        };

        _logger.Info(
            "MAGI 合议完成: GuildId={GuildId}, UserId={UserId}, Decision={Decision}, Confidence={Confidence}, Script={Script}, Votes={Escalate}:{Dismiss}, Debated={Debated}, Supplements={Supplements}, Calls={Calls}, CacheHit={CacheHit}%, TookMs={TookMs}",
            trigger.GuildId,
            trigger.UserId,
            solomon.Decision,
            solomon.Confidence,
            solomon.ScriptSuspected,
            finalEscalateCount,
            finalDismissCount,
            needDebate,
            supplements.Count,
            callsCount,
            cacheHitPercent.ToString("0.0"),
            stopwatch.ElapsedMilliseconds);

        return new TriageOutcome
        {
            ShouldEscalate = shouldEscalate,
            Snapshot = snapshot,
            VerifiedThreadIds = trigger.InvolvedThreadIds,
            VerifiedEvidenceMessageIds = trigger.EvidenceMessageIds,
        };
    }

    private async Task<(T Output, AiUsage Usage)> CallStageAsync<T>(
        string model,
        AiReasoningEffort effort,
        string input,
        JsonTypeInfo<T> typeInfo,
        string stageLabel,
        CancellationToken cancellationToken)
    {
        var completion = await _aiClient.CompleteAsync(
            new AiCompletionRequest
            {
                Instructions = MagiCouncilPrompts.SharedInstructions,
                Input = input,
                Model = model,
                Effort = effort,
                Output = AiOutputFormat.JsonObject,
                MaxOutputTokens = DefaultMaxOutputTokens,
            },
            cancellationToken);

        if (TryDeserializeStructured(completion, typeInfo, out var parsed, out var parseError))
        {
            return (parsed, completion.Usage);
        }

        _logger.Warning("MAGI 节点 {Stage} 输出格式异常，尝试一次修复: {Error}", stageLabel, parseError);

        var repairCompletion = await _aiClient.CompleteAsync(
            new AiCompletionRequest
            {
                Instructions = MagiCouncilPrompts.SharedInstructions,
                Input = $"""
                    {input}

                    ---
                    上一次输出无法按目标 JSON 结构解析（原因：{parseError}）。
                    上一次输出摘要：
                    {TrimSnippet(completion.Text, 800)}

                    请严格仅输出单个合法的纯 JSON 对象，不要附加任何解释或 Markdown 代码块，并确保包含所有必填字段。
                    """,
                Model = model,
                Effort = AiReasoningEffort.None,
                Output = AiOutputFormat.JsonObject,
                MaxOutputTokens = DefaultMaxOutputTokens,
            },
            cancellationToken);

        var mergedUsage = new AiUsage
        {
            InputTokens = completion.Usage.InputTokens + repairCompletion.Usage.InputTokens,
            CachedInputTokens = completion.Usage.CachedInputTokens + repairCompletion.Usage.CachedInputTokens,
            OutputTokens = completion.Usage.OutputTokens + repairCompletion.Usage.OutputTokens,
            ReasoningTokens = completion.Usage.ReasoningTokens + repairCompletion.Usage.ReasoningTokens,
        };

        if (TryDeserializeStructured(repairCompletion, typeInfo, out var repaired, out var repairError))
        {
            return (repaired, mergedUsage);
        }

        throw new AiResponseFormatException(
            $"MAGI 节点 {stageLabel} 修复后仍无法解析为 {typeInfo.Type.Name}: {repairError}",
            TrimSnippet(repairCompletion.Text, 500));
    }

    private static bool TryDeserializeStructured<T>(
        AiCompletion completion,
        JsonTypeInfo<T> typeInfo,
        out T value,
        out string error)
    {
        value = default!;
        error = string.Empty;

        if (completion.FinishReason != AiFinishReason.Completed)
        {
            error = $"FinishReason={completion.FinishReason}";
            return false;
        }

        if (completion.Structured is not { } structured)
        {
            error = "未返回结构化 JSON 对象";
            return false;
        }

        try
        {
            var deserialized = JsonSerializer.Deserialize(structured, typeInfo);
            if (deserialized is null)
            {
                error = "反序列化结果为 null";
                return false;
            }

            value = deserialized;
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string BuildR1TranscriptBlock(IReadOnlyList<CouncilMemberOpinion> members)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 第一轮独立盲审记录");
        foreach (var m in members)
        {
            sb.AppendLine(
                $"- **{m.Role}** [{m.Vote}/{m.Confidence}|反规避={m.AntiEvasionSuspected}|疑似脚本={m.ScriptSuspected}]：一句话=\"{m.OneLiner}\" | 陈述：{m.Statement} | 质询：{m.Challenge}");
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildR2TranscriptBlock(IReadOnlyList<CouncilMemberOpinion> members)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 第二轮交叉交锋记录");
        foreach (var m in members)
        {
            sb.AppendLine(
                $"- **{m.Role}** [{m.EffectiveVote}/{m.EffectiveConfidence}|改票={m.ChangedMind}|反规避={m.RevisedAntiEvasionSuspected ?? m.AntiEvasionSuspected}|疑似脚本={m.RevisedScriptSuspected ?? m.ScriptSuspected}]：一句话=\"{m.EffectiveOneLiner}\" | 回应：{m.Rebuttal}");
        }

        return sb.ToString().TrimEnd();
    }

    private static string TrimSnippet(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= maxLength ? text : text[..maxLength];
    }
}
