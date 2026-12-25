using System.Security.Cryptography;
using System.Text;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Health;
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
    private readonly IAiClient? _aiClient;
    private readonly ForumMessageCache _cache;
    private readonly ViolationLedgerService _ledger;
    private readonly ScriptPenaltyService? _scriptPenalties;
    private readonly IModerationHealthReporter _healthReporter;

    public ModerationTriageService(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        IAiAgentRunner agentRunner,
        ForumMessageCache cache,
        ViolationLedgerService ledger,
        IAiClient? aiClient = null,
        ScriptPenaltyService? scriptPenalties = null)
        : this(logger, configLoader, agentRunner, cache, ledger, aiClient, scriptPenalties, healthReporter: null)
    {
    }

    internal ModerationTriageService(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        IAiAgentRunner agentRunner,
        ForumMessageCache cache,
        ViolationLedgerService ledger,
        IAiClient? aiClient,
        ScriptPenaltyService? scriptPenalties,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Triage.ModerationTriageService");
        _configLoader = configLoader;
        _agentRunner = agentRunner;
        _aiClient = aiClient;
        _cache = cache;
        _ledger = ledger;
        _scriptPenalties = scriptPenalties;
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
    }

    /// <summary>执行 AI 预审；永不抛出业务异常，故障时自动降级为转交人工审批。</summary>
    public Task<TriageOutcome> EvaluateAsync(
        DetectionTrigger trigger,
        int cleanResetDays,
        CancellationToken cancellationToken,
        int newThreadMaxAgeDays = 30,
        int burstMergeMinutes = 2,
        TriageMode? triageModeOverride = null) =>
        EvaluateAsync(trigger, cleanResetDays, snapshotCutoff: null, cancellationToken, newThreadMaxAgeDays, burstMergeMinutes, triageModeOverride);

    /// <summary>
    /// 执行 AI 预审（支持传入 <paramref name="snapshotCutoff"/> 用于按历史触发时刻做离线回放评测）。
    /// </summary>
    internal async Task<TriageOutcome> EvaluateAsync(
        DetectionTrigger trigger,
        int cleanResetDays,
        DateTimeOffset? snapshotCutoff,
        CancellationToken cancellationToken,
        int newThreadMaxAgeDays = 30,
        int burstMergeMinutes = 2,
        TriageMode? triageModeOverride = null)
    {
        var aiConfig = _configLoader.Value.AiConfig;
        if (!aiConfig.Enabled)
        {
            return BuildFallback(trigger, "已关闭 AI 预审（AiConfig.Enabled = false），直接转人工审批");
        }

        var effectiveMode = triageModeOverride
                            ?? (_configLoader.Value.GuildConfigs.TryGetValue(trigger.GuildId, out var guildConfig)
                                ? guildConfig.TriageMode
                                : TriageMode.MagiCouncil);

        if (effectiveMode == TriageMode.MagiCouncil && _aiClient is not null)
        {
            if (!_aiClient.IsAvailable)
            {
                _logger.Warning("MAGI 合议庭未配置 API Key，已降级转人工: GuildId={GuildId}, UserId={UserId}",
                    trigger.GuildId, trigger.UserId);
                return BuildFallback(trigger, "未配置 AI API Key（密钥文件、环境变量与运行期均未设置），已跳过 AI 预审并转人工审批");
            }

            try
            {
                var magiRunner = new MagiCouncilTriageRunner(_logger, _aiClient, _cache, _ledger, _scriptPenalties);
                var outcome = await magiRunner.RunAsync(
                    trigger,
                    aiConfig,
                    cleanResetDays,
                    snapshotCutoff,
                    newThreadMaxAgeDays,
                    burstMergeMinutes,
                    cancellationToken);
                ResolveAiIncidents();
                return outcome;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return HandleTriageException(ex, trigger, "MAGI 合议");
            }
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
            _ledger,
            referenceTime: trigger.DetectedAt,
            snapshotCutoff: snapshotCutoff,
            newThreadMaxAgeDays: newThreadMaxAgeDays,
            burstMergeMinutes: burstMergeMinutes);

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
            var isScriptDetected = trigger.MatchedRules.Contains(ModerationRuleKind.ScriptPatternSuspected)
                                   || verdict.ScriptSuspected;
            var escalatedByLowConfidence = verdict.Decision == TriageDecision.Dismiss
                                           && verdict.Confidence == TriageConfidence.Low;
            var shouldEscalate = verdict.Decision == TriageDecision.Escalate
                                 || escalatedByLowConfidence
                                 || isScriptDetected;

            var verifiedThreads = VerifyThreadIds(trigger, verdict.InvolvedThreadIds);
            var verifiedMessages = VerifyMessageIds(trigger, verdict.KeyEvidenceMessageIds);
            var toolTraceSummary = FormatToolTraces(agentResult.Traces, agentResult.ForcedFinalTurn, agentResult.FormatRepairTurnsUsed);
            var tokenSummary = $"in={agentResult.TotalUsage.InputTokens}(cache={agentResult.TotalUsage.CachedInputTokens}), out={agentResult.TotalUsage.OutputTokens}, think={agentResult.TotalUsage.ReasoningTokens}";

            var snapshot = new TriageSnapshot
            {
                Decision = verdict.Decision,
                Confidence = verdict.Confidence,
                Summary = string.IsNullOrWhiteSpace(verdict.Summary)
                    ? TriageTextSanitizer.NormalizeSummary(trigger.Summary)
                    : TriageTextSanitizer.NormalizeSummary(verdict.Summary),
                AntiEvasionSuspected = verdict.AntiEvasionSuspected || verdict.ScriptSuspected,
                AntiEvasionNote = (verdict.AntiEvasionSuspected || verdict.ScriptSuspected) && !string.IsNullOrWhiteSpace(verdict.AntiEvasionNote)
                    ? TriageTextSanitizer.ToPlainText(verdict.AntiEvasionNote, TriageTextSanitizer.AntiEvasionNoteMaxLength)
                    : null,
                ScriptSuspected = verdict.ScriptSuspected,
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

            ResolveAiIncidents();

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
            return HandleTriageException(ex, trigger, "AI 预审");
        }
    }

    private void ResolveAiIncidents()
    {
        _healthReporter.ResolveIncidentIfActive("AI", "ai-auth", "风控 AI 预审鉴权已恢复正常");
        _healthReporter.ResolveIncidentIfActive("AI", "ai-balance", "风控 AI 预审余额已恢复正常");
        _healthReporter.ResolveIncidentIfActive("AI", "ai-transient", "风控 AI 预审调用已恢复正常");
    }

    private TriageOutcome HandleTriageException(Exception ex, DetectionTrigger trigger, string modeLabel)
    {
        switch (ex)
        {
            case AiNotConfiguredException:
                _logger.Warning("{Mode} 未配置 API Key，已降级转人工: GuildId={GuildId}, UserId={UserId}, Message={Message}",
                    modeLabel, trigger.GuildId, trigger.UserId, ex.Message);
                return BuildFallback(trigger, "未配置 AI API Key（密钥文件、环境变量与运行期均未设置），已跳过 AI 预审并转人工审批");

            case AiAuthenticationException:
                _logger.Error(ex, "{Mode} API 密钥鉴权失败，已自动降级转人工审批: GuildId={GuildId}, UserId={UserId}",
                    modeLabel, trigger.GuildId, trigger.UserId);
                _healthReporter.ReportIncident(
                    "AI",
                    IncidentSeverity.Error,
                    "风控 AI 预审 API 密钥鉴权失败",
                    $"模式 {modeLabel}, GuildId={trigger.GuildId}, UserId={trigger.UserId}: {ex.Message}",
                    "ai-auth");
                return BuildFallback(trigger, $"AI 预审异常（{ex.GetType().Name}），已自动转交人工审批");

            case AiInsufficientBalanceException:
                _logger.Error(ex, "{Mode} 账户余额不足，已自动降级转人工审批: GuildId={GuildId}, UserId={UserId}",
                    modeLabel, trigger.GuildId, trigger.UserId);
                _healthReporter.ReportIncident(
                    "AI",
                    IncidentSeverity.Error,
                    "风控 AI 预审账户余额不足",
                    $"模式 {modeLabel}, GuildId={trigger.GuildId}, UserId={trigger.UserId}: {ex.Message}",
                    "ai-balance");
                return BuildFallback(trigger, $"AI 预审异常（{ex.GetType().Name}），已自动转交人工审批");

            case AiResponseFormatException formatEx:
                _logger.Warning(
                    formatEx,
                    "{Mode} 输出格式异常，已自动降级转人工审批: GuildId={GuildId}, UserId={UserId}, ResponseLength={Length}, ResponseHash={Hash}",
                    modeLabel,
                    trigger.GuildId,
                    trigger.UserId,
                    formatEx.ResponseBody?.Length ?? 0,
                    ShortResponseHash(formatEx.ResponseBody));
                _healthReporter.ReportIncident(
                    "AI",
                    IncidentSeverity.Warning,
                    "风控 AI 预审输出格式异常（已降级人工）",
                    $"模式 {modeLabel}, GuildId={trigger.GuildId}, UserId={trigger.UserId}, Hash={ShortResponseHash(formatEx.ResponseBody)}: {formatEx.Message}",
                    "ai-transient");
                return BuildFallback(trigger, "AI 预审异常（AiResponseFormatException），已自动转交人工审批");

            case OperationCanceledException:
                _logger.Warning(ex, "{Mode} 超时，已自动降级转人工审批: GuildId={GuildId}, UserId={UserId}",
                    modeLabel, trigger.GuildId, trigger.UserId);
                _healthReporter.ReportIncident(
                    "AI",
                    IncidentSeverity.Warning,
                    "风控 AI 预审超时（已降级人工）",
                    $"模式 {modeLabel}, GuildId={trigger.GuildId}, UserId={trigger.UserId}: {ex.Message}",
                    "ai-transient");
                return BuildFallback(trigger, $"AI 预审异常（{ex.GetType().Name}），已自动转交人工审批");

            default:
                _logger.Warning(ex, "{Mode} 失败，已自动降级转人工审批: GuildId={GuildId}, UserId={UserId}",
                    modeLabel, trigger.GuildId, trigger.UserId);
                _healthReporter.ReportIncident(
                    "AI",
                    IncidentSeverity.Warning,
                    "风控 AI 预审调用失败（已降级人工）",
                    $"模式 {modeLabel}, GuildId={trigger.GuildId}, UserId={trigger.UserId} ({ex.GetType().Name}): {ex.Message}",
                    "ai-transient");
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

    private static string ShortResponseHash(string? body) =>
        string.IsNullOrEmpty(body)
            ? "none"
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..8];

    private static string FormatToolTraces(
        IReadOnlyList<AiAgentToolTrace> traces,
        bool forcedFinalTurn,
        int formatRepairTurnsUsed)
    {
        var sb = new StringBuilder();
        if (traces.Count == 0)
        {
            sb.Append("未调用工具");
        }
        else
        {
            for (var i = 0; i < traces.Count; i++)
            {
                var trace = traces[i];
                if (i > 0)
                {
                    sb.Append(" → ");
                }

                sb.Append($"T{trace.Turn}:{trace.ToolName}({(trace.Succeeded ? "ok" : "err")})");
            }
        }

        if (forcedFinalTurn)
        {
            sb.Append(" [强制收口]");
        }

        if (formatRepairTurnsUsed > 0)
        {
            sb.Append($" [格式修复×{formatRepairTurnsUsed}]");
        }

        return sb.ToString();
    }
}
