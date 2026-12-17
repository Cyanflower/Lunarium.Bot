using System.Text;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Triage;

/// <summary>单次 AI 预审的最终产出（含是否上报决策、校验后的涉事帖/证据与预审快照）。</summary>
public sealed record TriageOutcome
{
    public required bool ShouldEscalate { get; init; }
    public required TriageSnapshot Snapshot { get; init; }
    public required IReadOnlyList<ulong> VerifiedThreadIds { get; init; }
    public required IReadOnlyList<ulong> VerifiedEvidenceMessageIds { get; init; }
}

/// <summary>
/// AI 预审协调服务：为触发事件调用 <see cref="IAiAgentRunner"/> 调查缓存上下文，
/// 并落实「低置信度强制升级」「AI 故障自动降级人工」「缓存白名单防 ID 幻觉」三大护栏。
/// </summary>
public sealed class ModerationTriageService
{
    private static readonly TimeSpan TriageTotalTimeout = TimeSpan.FromSeconds(300);

    private readonly ILogger _logger;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly IAiAgentRunner _agentRunner;
    private readonly ForumMessageCache _cache;
    private readonly ViolationLedgerService _ledger;

    public ModerationTriageService(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        IAiAgentRunner agentRunner,
        ForumMessageCache cache,
        ViolationLedgerService ledger)
    {
        _logger = logger.ForContext("Triage.ModerationTriageService");
        _configLoader = configLoader;
        _agentRunner = agentRunner;
        _cache = cache;
        _ledger = ledger;
    }

    /// <summary>执行 AI 预审；永不抛出业务异常，故障时自动降级为转交人工审批。</summary>
    public async Task<TriageOutcome> EvaluateAsync(
        DetectionTrigger trigger,
        int cleanResetDays,
        CancellationToken cancellationToken)
    {
        var aiConfig = _configLoader.Value.AiConfig;
        if (!aiConfig.Enabled)
        {
            return BuildFallback(trigger, "已关闭 AI 预审（AiConfig.Enabled = false），直接转人工审批");
        }

        if (!_agentRunner.IsAvailable)
        {
            _logger.Warning("AI 预审未配置 API Key，已降级转人工: GuildId={GuildId}, UserId={UserId}",
                trigger.GuildId, trigger.UserId);
            return BuildFallback(trigger, "未配置 AI API Key（密钥文件、环境变量与运行期均未设置），已跳过 AI 预审并转人工审批");
        }

        var tools = ModerationTriageTools.BuildForGuild(
            trigger.GuildId,
            trigger.UserId,
            cleanResetDays,
            _cache,
            _ledger);

        var totalTimeout = TimeSpan.FromSeconds(Math.Max((int)TriageTotalTimeout.TotalSeconds, aiConfig.RequestTimeoutSeconds));

        var request = new AiAgentRequest
        {
            Instructions = ModerationTriagePrompts.SystemInstructions,
            Input = BuildTriggerInput(trigger),
            Tools = tools,
            Model = aiConfig.DefaultModel,
            Effort = aiConfig.ParseReasoningEffort(),
            MaxTurns = 6,
            TotalTimeout = totalTimeout,
            MaxToolOutputChars = 12_000,
            MaxOutputTokens = 384000,
        };

        try
        {
            var agentResult = await _agentRunner.RunAsync(
                request,
                ModerationJsonContext.Relaxed.TriageVerdict,
                cancellationToken);

            var verdict = agentResult.Output;
            var escalatedByLowConfidence = verdict.Decision == TriageDecision.Dismiss
                                           && verdict.Confidence == TriageConfidence.Low;
            var shouldEscalate = verdict.Decision == TriageDecision.Escalate || escalatedByLowConfidence;

            var verifiedThreads = VerifyThreadIds(trigger, verdict.InvolvedThreadIds);
            var verifiedMessages = VerifyMessageIds(trigger, verdict.KeyEvidenceMessageIds);
            var toolTraceSummary = FormatToolTraces(agentResult.Traces, agentResult.ForcedFinalTurn);
            var tokenSummary = $"in={agentResult.TotalUsage.InputTokens}(cache={agentResult.TotalUsage.CachedInputTokens}), out={agentResult.TotalUsage.OutputTokens}, think={agentResult.TotalUsage.ReasoningTokens}";

            var snapshot = new TriageSnapshot
            {
                Decision = verdict.Decision,
                Confidence = verdict.Confidence,
                Summary = string.IsNullOrWhiteSpace(verdict.Summary) ? trigger.Summary : verdict.Summary.Trim(),
                AntiEvasionSuspected = verdict.AntiEvasionSuspected,
                AntiEvasionNote = string.IsNullOrWhiteSpace(verdict.AntiEvasionNote) ? null : verdict.AntiEvasionNote.Trim(),
                AiFallback = false,
                EscalatedDueToLowConfidence = escalatedByLowConfidence,
                TurnsUsed = agentResult.TurnsUsed,
                ToolTraceSummary = toolTraceSummary,
                TokenSummary = tokenSummary,
                CompletedAt = DateTimeOffset.UtcNow,
            };

            _logger.Info(
                "AI 预审完成: GuildId={GuildId}, UserId={UserId}, Decision={Decision}, Confidence={Confidence}, Escalate={Escalate}, Turns={Turns}, Tools={ToolCount}",
                trigger.GuildId, trigger.UserId, verdict.Decision, verdict.Confidence, shouldEscalate, agentResult.TurnsUsed, agentResult.Traces.Count);

            return new TriageOutcome
            {
                ShouldEscalate = shouldEscalate,
                Snapshot = snapshot,
                VerifiedThreadIds = verifiedThreads,
                VerifiedEvidenceMessageIds = verifiedMessages,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "AI 预审失败，已自动降级转人工审批: GuildId={GuildId}, UserId={UserId}",
                trigger.GuildId, trigger.UserId);
            return BuildFallback(trigger, $"AI 预审异常（{ex.GetType().Name}），已自动转交人工审批");
        }
    }

    /// <summary>从缓存构建落盘证据快照列表。</summary>
    public List<EvidenceSnapshot> BuildEvidenceSnapshots(ulong guildId, IReadOnlyList<ulong> messageIds)
    {
        var list = new List<EvidenceSnapshot>(messageIds.Count);
        var seen = new HashSet<ulong>();

        foreach (var msgId in messageIds)
        {
            if (!seen.Add(msgId))
            {
                continue;
            }

            var cached = _cache.GetMessage(guildId, msgId);
            if (cached is null)
            {
                continue;
            }

            int? lifeSec = cached.DeletedAt is { } delAt
                ? Math.Max(0, (int)Math.Round((delAt - cached.CreatedAt).TotalSeconds))
                : null;

            list.Add(new EvidenceSnapshot
            {
                MessageId = cached.MessageId,
                ThreadId = cached.ThreadId,
                AuthorId = cached.AuthorId,
                AuthorDisplayName = cached.AuthorDisplayName,
                CreatedAt = cached.CreatedAt,
                Content = cached.Content,
                MediaSummary = cached.MediaSummary,
                DeletedAt = cached.DeletedAt,
                LifeSeconds = lifeSec,
                DeleteActorKind = cached.DeleteActorKind,
            });
        }

        return list;
    }

    private IReadOnlyList<ulong> VerifyThreadIds(DetectionTrigger trigger, List<ulong>? aiThreads)
    {
        var valid = new List<ulong>(trigger.InvolvedThreadIds);
        var seen = new HashSet<ulong>(trigger.InvolvedThreadIds);

        foreach (var tid in aiThreads ?? [])
        {
            if (tid == 0 || seen.Contains(tid))
            {
                continue;
            }

            // 仅接纳真实存在于本服缓存中的帖子 ID，杜绝模型幻觉。
            var meta = _cache.GetThreadMeta(trigger.GuildId, tid);
            if (meta is null)
            {
                continue;
            }

            // 若为 OP 违规，附加帖子必须是该嫌疑人名下的帖子。
            if (trigger.IsOpViolation && meta.OwnerId != trigger.UserId)
            {
                continue;
            }

            seen.Add(tid);
            valid.Add(tid);
        }

        return valid;
    }

    private IReadOnlyList<ulong> VerifyMessageIds(DetectionTrigger trigger, List<ulong>? aiMessages)
    {
        var valid = new List<ulong>(trigger.EvidenceMessageIds);
        var seen = new HashSet<ulong>(trigger.EvidenceMessageIds);

        foreach (var mid in aiMessages ?? [])
        {
            if (mid == 0 || seen.Contains(mid))
            {
                continue;
            }

            if (_cache.GetMessage(trigger.GuildId, mid) is not null)
            {
                seen.Add(mid);
                valid.Add(mid);
            }
        }

        return valid;
    }

    private static TriageOutcome BuildFallback(DetectionTrigger trigger, string reason) => new()
    {
        ShouldEscalate = true,
        Snapshot = new TriageSnapshot
        {
            Decision = TriageDecision.Escalate,
            Confidence = TriageConfidence.Low,
            Summary = trigger.Summary,
            AiFallback = true,
            FallbackReason = reason,
            CompletedAt = DateTimeOffset.UtcNow,
        },
        VerifiedThreadIds = trigger.InvolvedThreadIds,
        VerifiedEvidenceMessageIds = trigger.EvidenceMessageIds,
    };

    private static string BuildTriggerInput(DetectionTrigger trigger)
    {
        var rules = string.Join(", ", trigger.MatchedRules.Select(r => r.DescribeForStaff()));
        var threads = string.Join(", ", trigger.InvolvedThreadIds);
        var evidence = string.Join(", ", trigger.EvidenceMessageIds);

        return $"""
            # 规则引擎触发报告
            - 服务器 ID: {trigger.GuildId}
            - 嫌疑人 ID: {trigger.UserId} ({trigger.UserDisplayName})
            - 涉事身份: {(trigger.IsOpViolation ? "OP（帖子作者）" : "非 OP（回帖用户）")}
            - 触发规则: {rules}
            - 规则摘要: {trigger.Summary}
            - 触发帖子 ID: {trigger.TriggerThreadId}
            - 触发消息 ID: {trigger.TriggerMessageId}
            - 规则圈定涉事帖子 IDs: [{threads}]
            - 规则圈定证据消息 IDs: [{evidence}]
            - 检测时间 (UTC): {trigger.DetectedAt:O}

            请先调用工具核实上下文与该用户近 24 小时行为，再输出最终 JSON 裁决。
            """;
    }

    private static string FormatToolTraces(IReadOnlyList<AiAgentToolTrace> traces, bool forcedFinalTurn)
    {
        if (traces.Count == 0)
        {
            return forcedFinalTurn ? "未调用工具（强制收口）" : "未调用工具";
        }

        var sb = new StringBuilder();
        for (var i = 0; i < traces.Count; i++)
        {
            var trace = traces[i];
            if (i > 0)
            {
                sb.Append(" → ");
            }

            sb.Append($"T{trace.Turn}:{trace.ToolName}({(trace.Succeeded ? "ok" : "err")})");
        }

        if (forcedFinalTurn)
        {
            sb.Append(" [强制收口]");
        }

        return sb.ToString();
    }
}
