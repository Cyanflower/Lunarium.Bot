using System.Net;
using Discord;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Archive;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>发往用户的温和提醒 DM 内容（第 1~3 档，不暴露操作管理员）。</summary>
public sealed record DmReminderPayload(
    ulong GuildId,
    ulong UserId,
    int AppliedTier,
    ModerationRuleKind PrimaryRule,
    string Reason,
    string? ThreadPenaltySummary,
    string NextEscalationHint,
    int CleanResetDays,
    ulong AppealChannelId = 0);

/// <summary>
/// 发往公示频道的脱敏公示内容。
/// <para>
/// 严格信息保护：不包含任何管理员/操作人 ID、不包含内部单号、不包含具体帖子链接。
/// </para>
/// </summary>
public sealed record PublicityPayload(
    ulong GuildId,
    ulong UserId,
    ModerationRuleKind PrimaryRule,
    int EffectiveTier,
    int ActiveStreakCount,
    int? TimeoutMinutes,
    ThreadEnforcementAction ThreadAction,
    int AffectedThreadCount,
    int? ThreadDurationMinutes,
    string NextEscalationHint,
    int CleanResetDays,
    ulong AppealChannelId = 0);

/// <summary>执行器所需的 Discord 写操作抽象（便于单元测试隔离 Discord REST）。</summary>
public interface IDiscordEnforcementGateway
{
    Task<(bool Sent, string? Error)> SendDmReminderAsync(
        DmReminderPayload payload,
        CancellationToken cancellationToken);

    Task<(bool Success, string? Error)> ApplyTimeoutAsync(
        ulong guildId,
        ulong userId,
        TimeSpan duration,
        string auditReason,
        CancellationToken cancellationToken);

    Task<(bool Success, string? Error)> RemoveTimeoutAsync(
        ulong guildId,
        ulong userId,
        string auditReason,
        CancellationToken cancellationToken);

    Task<(ulong MessageId, string? Error)> SendPublicityAsync(
        ulong channelId,
        PublicityPayload payload,
        CancellationToken cancellationToken);

    Task<(ulong MessageId, string? Error)> SendCardAsync(
        ulong channelId,
        MessageComponent card,
        CancellationToken cancellationToken);

    Task<bool> EditCardAsync(
        ulong channelId,
        ulong messageId,
        MessageComponent card,
        CancellationToken cancellationToken);

    Task<ulong> FetchThreadOwnerIdAsync(
        ulong threadId,
        CancellationToken cancellationToken);
}

/// <summary>管理员审批/手动处罚时传入的执行参数。</summary>
public sealed record CaseExecutionInput
{
    public required int Tier { get; init; }
    public required bool ApplyOpThreadPenalty { get; init; }
    public required string EffectiveReason { get; init; }
    /// <summary>是否为前 3 次提醒档 + AI High 置信度触发的自动温和提醒。</summary>
    public bool AutoExecuted { get; init; }
    /// <summary>可选：面向用户私信提醒的中性说明（留空时由触发规则生成，避免直接发送内部 AI 审单摘要）。</summary>
    public string? DmNoticeReason { get; init; }
    public int? CustomTimeoutMinutes { get; init; }
    public bool DisableTimeout { get; init; }
    public ThreadEnforcementAction? CustomThreadAction { get; init; }
    public int? CustomThreadDurationMinutes { get; init; }
    public bool CustomThreadPermanent { get; init; }
    public ulong PublicityChannelId { get; init; }
    public ulong AppealChannelId { get; init; }
    public int CleanResetDays { get; init; } = 7;
}

/// <summary>
/// 步骤级幂等处罚执行器：
/// 1) 用户侧动作（第 1~3 档温和 DM 提醒，失败仅标注警告；第 4~8 档禁言）
/// 2) 涉事帖 Archive RPC（每帖固定确定性 <c>SequenceId = mod-{CaseId}-t-{ThreadId}</c>）
/// 3) 写入违规账本（不因重试重复记账）
/// 4) 第 4 档及以上发送严格脱敏处罚公示（无管理/操作人、无内部单号、无帖子链接）
/// 任一可重试步骤失败进入 <see cref="ModerationCaseStatus.PartialFailed"/>，支持安全断点续跑。
/// </summary>
public sealed class EnforcementExecutor
{
    private readonly ILogger _logger;
    private readonly ILogger _audit;
    private readonly ModerationCaseStore _caseStore;
    private readonly ViolationLedgerService _ledger;
    private readonly ScriptPenaltyService? _scriptPenalties;
    private readonly IArchiveRpcClient _archiveRpc;
    private readonly IDiscordEnforcementGateway _discordGateway;
    private readonly IModerationHealthReporter _healthReporter;

    public EnforcementExecutor(
        ILogger logger,
        ModerationCaseStore caseStore,
        ViolationLedgerService ledger,
        IArchiveRpcClient archiveRpc,
        IDiscordEnforcementGateway discordGateway,
        ScriptPenaltyService? scriptPenalties = null)
        : this(logger, caseStore, ledger, archiveRpc, discordGateway, scriptPenalties, healthReporter: null)
    {
    }

    internal EnforcementExecutor(
        ILogger logger,
        ModerationCaseStore caseStore,
        ViolationLedgerService ledger,
        IArchiveRpcClient archiveRpc,
        IDiscordEnforcementGateway discordGateway,
        ScriptPenaltyService? scriptPenalties,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Enforcement.EnforcementExecutor");
        _audit = logger.ForContext("Audit.Enforcement");
        _caseStore = caseStore;
        _ledger = ledger;
        _scriptPenalties = scriptPenalties;
        _archiveRpc = archiveRpc;
        _discordGateway = discordGateway;
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
    }

    /// <summary>
    /// 首次执行或断点重试执行一张风控单据。
    /// 首次执行传入 <paramref name="initialInput"/>；断点重试时传 <c>null</c> 复用已落盘的执行计划。
    /// </summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> ExecuteCaseAsync(
        int caseId,
        CaseExecutionInput? initialInput,
        ulong actorId,
        CancellationToken cancellationToken)
    {
        using var caseLock = await _caseStore.AcquireCaseLockAsync(caseId, cancellationToken);

        var current = _caseStore.GetCase(caseId);
        if (current is null)
        {
            return (false, $"未找到单据 {ModerationCase.FormatId(caseId)}", null);
        }

        var isRetry = initialInput is null;
        if (isRetry)
        {
            if (current.Status != ModerationCaseStatus.PartialFailed || current.Execution is null)
            {
                return (false, $"单据 {current} 当前状态为 {current.Status}，不可重试", current);
            }
        }
        else
        {
            if (current.Status is not (ModerationCaseStatus.PendingReview or ModerationCaseStatus.Executing))
            {
                return (false, $"单据 {current} 当前状态为 {current.Status}，不可重复执行", current);
            }
        }

        var now = DateTimeOffset.UtcNow;
        var cleanResetDays = initialInput?.CleanResetDays ?? 7;
        ResolvedPunishmentPlan plan;

        if (!isRetry)
        {
            var input = initialInput!;
            plan = PunishmentTierTable.ResolvePlan(
                tier: input.Tier,
                applyOpThreadPenalty: input.ApplyOpThreadPenalty,
                customTimeoutMinutes: input.CustomTimeoutMinutes,
                disableTimeout: input.DisableTimeout,
                customThreadAction: input.CustomThreadAction,
                customThreadDurationMinutes: input.CustomThreadDurationMinutes,
                customThreadPermanent: input.CustomThreadPermanent);

            var execution = BuildInitialExecutionState(current, plan, input.EffectiveReason, input.DmNoticeReason, input.AutoExecuted);

            current = (await _caseStore.UpdateCaseAsync(caseId, c =>
            {
                c.Status = ModerationCaseStatus.Executing;
                c.PublicityChannelId = input.PublicityChannelId;
                c.AppealChannelId = input.AppealChannelId;
                c.Execution = execution;
                c.OperationLogs.Add(new CaseOperationLog
                {
                    Timestamp = now,
                    ActorId = actorId,
                    Action = input.AutoExecuted ? $"自动提醒第{plan.Tier}档" : "审批执行",
                    Detail = input.AutoExecuted
                        ? $"前 {PunishmentTierTable.ReminderOnlyMaxTier} 次提醒档 + AI High 置信度 Escalate，系统自动发送提醒并记账"
                        : $"按第 {plan.Tier} 档开始执行" + (plan.CustomOverrideNote is null ? string.Empty : $"（{plan.CustomOverrideNote}）"),
                });
            }))!;
        }
        else
        {
            var existingExec = current.Execution!;
            var spec = PunishmentTierTable.GetSpec(existingExec.AppliedTier);
            plan = new ResolvedPunishmentPlan
            {
                Tier = existingExec.AppliedTier,
                ApplyOpThreadPenalty = existingExec.ApplyOpThreadPenalty,
                IsReminderOnly = existingExec.UserStep.IsReminderOnly,
                TimeoutMinutes = existingExec.UserStep.TimeoutMinutes,
                ThreadAction = existingExec.ThreadSteps.FirstOrDefault()?.Action ?? ThreadEnforcementAction.None,
                ThreadDurationMinutes = existingExec.ThreadSteps.FirstOrDefault()?.DurationMinutes,
                ShouldPublicize = spec.ShouldPublicize || (!existingExec.UserStep.IsReminderOnly && existingExec.UserStep.TimeoutMinutes is > 0),
                RequiresManualPermissionReview = spec.RequiresManualPermissionReview,
                NextEscalationHint = spec.NextEscalationHint,
                CustomOverrideNote = existingExec.CustomOverrideNote,
            };

            current = (await _caseStore.UpdateCaseAsync(caseId, c =>
            {
                c.Status = ModerationCaseStatus.Executing;
                c.OperationLogs.Add(new CaseOperationLog
                {
                    Timestamp = now,
                    ActorId = actorId,
                    Action = "重试失败步骤",
                    Detail = "开始续跑未完成步骤（复用确定性 SequenceId）",
                });
            }))!;
        }

        var exec = current.Execution!;
        var primaryRule = current.TriggeredRules.FirstOrDefault(ModerationRuleKind.ManualAntiEvasion);

        // ── Step 1: 用户侧动作（第 1~3 档温和 DM 提醒 / 第 4~8 档禁言） ──
        if (exec.UserStep.Status is ExecutionStepStatus.Pending or ExecutionStepStatus.Failed)
        {
            if (exec.UserStep.IsReminderOnly)
            {
                var threadSummary = BuildThreadPenaltySummary(exec.ThreadSteps);
                var dmResult = await _discordGateway.SendDmReminderAsync(
                    new DmReminderPayload(
                        GuildId: current.GuildId,
                        UserId: current.TargetUserId,
                        AppliedTier: exec.AppliedTier,
                        PrimaryRule: primaryRule,
                        Reason: ResolveDmNoticeReason(current, exec),
                        ThreadPenaltySummary: threadSummary,
                        NextEscalationHint: plan.NextEscalationHint,
                        CleanResetDays: cleanResetDays,
                        AppealChannelId: current.AppealChannelId),
                    cancellationToken);

                if (dmResult.Sent)
                {
                    exec.UserStep.Status = ExecutionStepStatus.Succeeded;
                    exec.UserStep.DmFailed = false;
                    exec.UserStep.Detail = "已私信发送提醒";
                }
                else
                {
                    // 按定稿约定：DM 失败不公开回退，仅在管理卡片上注明 DM 失败，不阻断结案。
                    exec.UserStep.Status = ExecutionStepStatus.SucceededWithWarning;
                    exec.UserStep.DmFailed = true;
                    exec.UserStep.Detail = $"DM 失败（{dmResult.Error ?? "对方可能已关闭私信"}），仅作记录未公开提醒";
                }
            }
            else if (exec.UserStep.TimeoutMinutes is { } minutes)
            {
                var duration = TimeSpan.FromMinutes(minutes);
                var auditReason = $"[{current}] 第{exec.AppliedTier}档: {exec.EffectiveReason}";
                var timeoutResult = await _discordGateway.ApplyTimeoutAsync(
                    current.GuildId,
                    current.TargetUserId,
                    duration,
                    auditReason,
                    cancellationToken);

                if (timeoutResult.Success)
                {
                    exec.UserStep.Status = ExecutionStepStatus.Succeeded;
                    exec.UserStep.TimeoutUntil = DateTimeOffset.UtcNow + duration;
                    exec.UserStep.Detail = $"已禁言 {PunishmentTierTable.FormatMinutes(minutes)}";
                }
                else
                {
                    exec.UserStep.Status = ExecutionStepStatus.Failed;
                    exec.UserStep.Detail = $"禁言失败: {timeoutResult.Error ?? "未知错误"}";
                }
            }
            else
            {
                exec.UserStep.Status = ExecutionStepStatus.Skipped;
                exec.UserStep.Detail = "已跳过禁言或提醒";
            }

            await _caseStore.UpdateCaseAsync(caseId, c => c.Execution = exec.Clone());
        }

        // ── Step 2: 涉事帖子 Archive RPC（每帖固定 SequenceId 幂等） ──
        foreach (var step in exec.ThreadSteps)
        {
            if (step.Status is not (ExecutionStepStatus.Pending or ExecutionStepStatus.Failed))
            {
                continue;
            }

            await ExecuteSingleThreadStepAsync(current, exec, step, actorId, cancellationToken);
            await _caseStore.UpdateCaseAsync(caseId, c => c.Execution = exec.Clone());
        }

        // ── Step 3: 写入违规账本（每个单据至多写入一次，仅记录实际生效措施，重试补齐后同步更新） ──
        var actualTimeoutMinutes = !exec.UserStep.IsReminderOnly
                                   && exec.UserStep.Status == ExecutionStepStatus.Succeeded
            ? exec.UserStep.TimeoutMinutes
            : null;
        var succeededThreadSteps = exec.ThreadSteps
            .Where(s => s.Action != ThreadEnforcementAction.None && s.Status == ExecutionStepStatus.Succeeded)
            .ToList();
        var succeededThreadSummary = BuildThreadPenaltySummary(succeededThreadSteps);

        var anyStepSucceeded = exec.UserStep.Status is ExecutionStepStatus.Succeeded or ExecutionStepStatus.SucceededWithWarning
                               || exec.ThreadSteps.Any(s => s.Status is ExecutionStepStatus.Succeeded or ExecutionStepStatus.SucceededWithWarning);
        var recordOnlyOverride = exec.UserStep.Status == ExecutionStepStatus.Skipped && exec.ThreadSteps.Count == 0;

        if (exec.LedgerRecordId is null && (anyStepSucceeded || recordOnlyOverride))
        {
            var record = await _ledger.RecordViolationAsync(
                guildId: current.GuildId,
                userId: current.TargetUserId,
                caseId: current.CaseId,
                effectiveTier: exec.AppliedTier,
                primaryRule: primaryRule,
                isOpViolation: current.IsOpViolation,
                reason: exec.EffectiveReason,
                actorId: actorId,
                timeoutMinutes: actualTimeoutMinutes,
                threadActionsSummary: succeededThreadSummary,
                executedAt: DateTimeOffset.UtcNow);

            exec.LedgerRecordId = record.RecordId;
            await _caseStore.UpdateCaseAsync(caseId, c => c.Execution = exec.Clone());
        }
        else if (exec.LedgerRecordId is { } existingRecordId)
        {
            await _ledger.UpdateExecutionOutcomeAsync(
                current.GuildId,
                existingRecordId,
                actualTimeoutMinutes,
                succeededThreadSummary);
        }

        // ── Step 3b: 疑似脚本案件写入独立永久脚本处罚档案（每单至多一次，仅审批执行后写入） ──
        if (_scriptPenalties is not null
            && current.IsScriptCase()
            && exec.ScriptPenaltyRecordId is null
            && exec.LedgerRecordId is not null)
        {
            var scriptRecord = await _scriptPenalties.RecordPenaltyAsync(
                guildId: current.GuildId,
                userId: current.TargetUserId,
                caseId: current.CaseId,
                ledgerRecordId: exec.LedgerRecordId,
                appliedTier: exec.AppliedTier,
                primaryRule: primaryRule,
                reason: exec.EffectiveReason,
                actorId: actorId,
                executedAt: DateTimeOffset.UtcNow);

            exec.ScriptPenaltyRecordId = scriptRecord.RecordId;
            await _caseStore.UpdateCaseAsync(caseId, c => c.Execution = exec.Clone());
        }

        // ── Step 4: 第 2 档及以上发送严格脱敏处罚公示（仅在无待重试核心失败步骤后发送，且仅统计实际生效措施） ──
        var coreStepsHaveFailure = exec.UserStep.Status == ExecutionStepStatus.Failed
                                   || exec.ThreadSteps.Any(s => s.Status == ExecutionStepStatus.Failed);

        if (!coreStepsHaveFailure
            && plan.ShouldPublicize
            && current.PublicityChannelId != 0
            && !exec.PublicitySent
            && exec.LedgerRecordId is not null)
        {
            var statusAfter = _ledger.GetUserStatus(current.GuildId, current.TargetUserId, cleanResetDays, DateTimeOffset.UtcNow);
            var firstSucceededThreadStep = succeededThreadSteps.FirstOrDefault();

            var pubPayload = new PublicityPayload(
                GuildId: current.GuildId,
                UserId: current.TargetUserId,
                PrimaryRule: primaryRule,
                EffectiveTier: exec.AppliedTier,
                ActiveStreakCount: Math.Max(1, statusAfter.ActiveStreakCount),
                TimeoutMinutes: actualTimeoutMinutes,
                ThreadAction: firstSucceededThreadStep?.Action ?? ThreadEnforcementAction.None,
                AffectedThreadCount: succeededThreadSteps.Count,
                ThreadDurationMinutes: firstSucceededThreadStep?.DurationMinutes,
                NextEscalationHint: plan.NextEscalationHint,
                CleanResetDays: cleanResetDays,
                AppealChannelId: current.AppealChannelId);

            var (pubMessageId, pubError) = await _discordGateway.SendPublicityAsync(
                current.PublicityChannelId,
                pubPayload,
                cancellationToken);

            if (pubMessageId != 0)
            {
                exec.PublicitySent = true;
                exec.PublicityError = null;
                _healthReporter.ResolveIncidentIfActive(
                    "Discord",
                    $"publicity-send:{current.GuildId}",
                    "处罚脱敏公示发送已恢复正常");
                await _caseStore.UpdateCaseAsync(caseId, c =>
                {
                    c.PublicityMessageId = pubMessageId;
                    c.Execution = exec.Clone();
                });
            }
            else
            {
                exec.PublicityError = pubError ?? "发送公示卡片失败";
                _healthReporter.ReportIncident(
                    "Discord",
                    IncidentSeverity.Warning,
                    "发送处罚脱敏公示失败",
                    $"单据 {current}，频道 {current.PublicityChannelId}: {pubError ?? "未知错误"}",
                    $"publicity-send:{current.GuildId}");
                await _caseStore.UpdateCaseAsync(caseId, c => c.Execution = exec.Clone());
            }
        }

        // ── Step 5: 汇总终态（Executed 或 PartialFailed） ──
        var shouldAttemptPublicity = !coreStepsHaveFailure
                                     && plan.ShouldPublicize
                                     && current.PublicityChannelId != 0
                                     && exec.LedgerRecordId is not null;
        var hasFailure = coreStepsHaveFailure
                         || (shouldAttemptPublicity && !exec.PublicitySent);

        var finalStatus = hasFailure ? ModerationCaseStatus.PartialFailed : ModerationCaseStatus.Executed;
        var finalSummary = hasFailure
            ? "部分步骤失败，可点击「重试失败步骤」续跑"
            : $"执行完成（账本 {FormatRecordId(exec.LedgerRecordId)}）";

        var updated = (await _caseStore.UpdateCaseAsync(caseId, c =>
        {
            c.Status = finalStatus;
            c.ClosedAt ??= DateTimeOffset.UtcNow;
            c.Execution = exec.Clone();
            c.OperationLogs.Add(new CaseOperationLog
            {
                Timestamp = DateTimeOffset.UtcNow,
                ActorId = actorId,
                Action = hasFailure ? "部分失败" : "执行完成",
                Detail = finalSummary,
            });
        }))!;

        _logger.Info(
            "风控单据执行结束: Case={Case}, GuildId={GuildId}, UserId={UserId}, Status={Status}, Tier={Tier}, RecordId={RecordId}",
            updated, updated.GuildId, updated.TargetUserId, finalStatus, exec.AppliedTier, exec.LedgerRecordId);
        _audit.Info(
            "处罚执行结束: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, ActorId={ActorId}, Status={Status}, Tier={Tier}, TimeoutMinutes={TimeoutMinutes}, ThreadActions={ThreadActions}, PublicitySent={PublicitySent}, RecordId={RecordId}",
            updated,
            updated.GuildId,
            updated.TargetUserId,
            actorId,
            finalStatus,
            exec.AppliedTier,
            actualTimeoutMinutes,
            succeededThreadSummary ?? "无",
            exec.PublicitySent,
            exec.LedgerRecordId);

        return (true, null, updated);
    }

    /// <summary>管理员在 <see cref="ModerationCaseStatus.PartialFailed"/> 时标记已人工接管结案。</summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> MarkManuallyResolvedAsync(
        int caseId,
        ulong actorId,
        CancellationToken cancellationToken)
    {
        using var caseLock = await _caseStore.AcquireCaseLockAsync(caseId, cancellationToken);
        var current = _caseStore.GetCase(caseId);
        if (current is null)
        {
            return (false, $"未找到单据 {ModerationCase.FormatId(caseId)}", null);
        }

        if (current.Status != ModerationCaseStatus.PartialFailed)
        {
            return (false, $"单据 {current} 当前状态不是部分失败，无法标记接管", current);
        }

        var updated = await _caseStore.UpdateCaseAsync(caseId, c =>
        {
            c.Status = ModerationCaseStatus.Executed;
            c.OperationLogs.Add(new CaseOperationLog
            {
                Timestamp = DateTimeOffset.UtcNow,
                ActorId = actorId,
                Action = "人工接管结案",
                Detail = "管理员确认其余失败步骤已手动处理完毕",
            });
        });

        if (updated is not null)
        {
            _audit.Info(
                "单据人工接管结案: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, ActorId={ActorId}",
                updated, updated.GuildId, updated.TargetUserId, actorId);
        }

        return (true, null, updated);
    }

    private async Task ExecuteSingleThreadStepAsync(
        ModerationCase modCase,
        CaseExecutionState exec,
        ThreadExecutionStep step,
        ulong actorId,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? expireAt = step.DurationMinutes is { } mins
            ? DateTimeOffset.UtcNow + TimeSpan.FromMinutes(mins)
            : null;
        var rpcReason = $"[{modCase}] {exec.EffectiveReason}";
        if (rpcReason.Length > 200)
        {
            rpcReason = rpcReason[..200];
        }

        if (step.Action == ThreadEnforcementAction.PriorityArchive)
        {
            var result = await _archiveRpc.AddPriorityArchiveAsync(
                new PriorityArchiveAddRequest
                {
                    GuildId = modCase.GuildId,
                    ThreadId = step.ThreadId,
                    OperatorId = actorId,
                    Reason = rpcReason,
                    ExpireAt = expireAt,
                    ArchiveImmediately = true,
                    OnlyExtendExpiration = true,
                    SequenceId = step.SequenceId,
                },
                cancellationToken);

            ApplyRpcOutcome(modCase, step, result.IsSuccess, result.StatusCode, result.ErrorMessage,
                $"已立即优先归档（{PunishmentTierTable.FormatDurationOrPermanent(step.DurationMinutes)}）");
        }
        else if (step.Action == ThreadEnforcementAction.ThreadLock)
        {
            var result = await _archiveRpc.LockThreadAsync(
                new ThreadLockRequest
                {
                    GuildId = modCase.GuildId,
                    ThreadId = step.ThreadId,
                    OperatorId = actorId,
                    Reason = rpcReason,
                    ExpireAt = expireAt,
                    OnlyExtendExpiration = true,
                    SequenceId = step.SequenceId,
                },
                cancellationToken);

            ApplyRpcOutcome(modCase, step, result.IsSuccess, result.StatusCode, result.ErrorMessage,
                $"已归档并锁帖（{PunishmentTierTable.FormatDurationOrPermanent(step.DurationMinutes)}）");
        }
        else
        {
            step.Status = ExecutionStepStatus.Skipped;
            step.Detail = "无需帖子处理";
        }
    }

    private void ApplyRpcOutcome(
        ModerationCase modCase,
        ThreadExecutionStep step,
        bool isSuccess,
        HttpStatusCode? statusCode,
        string? errorMessage,
        string successDetail)
    {
        if (isSuccess)
        {
            step.Status = ExecutionStepStatus.Succeeded;
            step.Detail = successDetail;
            _healthReporter.ResolveIncidentIfActive("Rpc", "archive-rpc-auth", "Archive RPC 鉴权已恢复正常");
            _healthReporter.ResolveIncidentIfActive("Rpc", "archive-rpc-unavailable", "Archive RPC 调用已恢复正常");
            return;
        }

        // 409（置顶保护冲突）或 404（帖子已删除）属于业务不可重试状态，记录告警而不卡死整个单据。
        if (statusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            step.Status = ExecutionStepStatus.SucceededWithWarning;
            step.Detail = $"已跳过（HTTP {(int)statusCode}: {errorMessage ?? "不可操作"}）";
            return;
        }

        step.Status = ExecutionStepStatus.Failed;
        step.Detail = statusCode is { } code
            ? $"Archive RPC 失败（HTTP {(int)code}: {errorMessage ?? "未知错误"}）"
            : $"Archive RPC 连接失败（{errorMessage ?? "未知错误"}）";

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _healthReporter.ReportIncident(
                "Rpc",
                IncidentSeverity.Error,
                "Archive RPC 鉴权失败",
                $"单据 {modCase} 帖子 {step.ThreadId} ({step.Action}) 返回 HTTP {(int)statusCode}: {errorMessage ?? "未知错误"}",
                "archive-rpc-auth");
            return;
        }

        _healthReporter.ReportIncident(
            "Rpc",
            IncidentSeverity.Warning,
            "Archive RPC 调用失败",
            $"单据 {modCase} 帖子 {step.ThreadId} ({step.Action}): {step.Detail}",
            "archive-rpc-unavailable");
    }

    private static CaseExecutionState BuildInitialExecutionState(
        ModerationCase modCase,
        ResolvedPunishmentPlan plan,
        string effectiveReason,
        string? dmNoticeReason,
        bool autoExecuted)
    {
        var threadSteps = new List<ThreadExecutionStep>();
        if (plan.ApplyOpThreadPenalty && plan.ThreadAction != ThreadEnforcementAction.None)
        {
            foreach (var threadId in modCase.InvolvedThreadIds.Distinct())
            {
                threadSteps.Add(new ThreadExecutionStep
                {
                    ThreadId = threadId,
                    Action = plan.ThreadAction,
                    DurationMinutes = plan.ThreadDurationMinutes,
                    SequenceId = $"mod-{modCase.CaseId}-t-{threadId}",
                    Status = ExecutionStepStatus.Pending,
                });
            }
        }

        return new CaseExecutionState
        {
            AppliedTier = plan.Tier,
            ApplyOpThreadPenalty = plan.ApplyOpThreadPenalty,
            AutoExecuted = autoExecuted,
            EffectiveReason = effectiveReason.Trim(),
            DmNoticeReason = string.IsNullOrWhiteSpace(dmNoticeReason) ? null : dmNoticeReason.Trim(),
            CustomOverrideNote = plan.CustomOverrideNote,
            UserStep = new UserExecutionStep
            {
                IsReminderOnly = plan.IsReminderOnly,
                TimeoutMinutes = plan.TimeoutMinutes,
                Status = ExecutionStepStatus.Pending,
            },
            ThreadSteps = threadSteps,
        };
    }

    private static string ResolveDmNoticeReason(ModerationCase modCase, CaseExecutionState exec)
    {
        if (!string.IsNullOrWhiteSpace(exec.DmNoticeReason))
        {
            return exec.DmNoticeReason;
        }

        var rules = modCase.TriggeredRules.Distinct().Select(r => r.DescribeForUserNotice()).ToList();
        return rules.Count == 0 ? "触发论坛秩序规则" : string.Join("；", rules);
    }

    private static string? BuildThreadPenaltySummary(IReadOnlyList<ThreadExecutionStep> steps)
    {
        if (steps.Count == 0)
        {
            return null;
        }

        var first = steps[0];
        return $"{PunishmentTierTable.FormatThreadAction(first.Action)} {PunishmentTierTable.FormatDurationOrPermanent(first.DurationMinutes)}（{steps.Count} 帖）";
    }

    private static string FormatRecordId(int? recordId) =>
        recordId is { } id ? ViolationRecord.FormatId(id) : "未记账";
}
