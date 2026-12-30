using System.Text.Json.Serialization;

namespace Lunarium.Bot.Moderation.Model;

[JsonConverter(typeof(JsonStringEnumConverter<ModerationCaseStatus>))]
public enum ModerationCaseStatus
{
    /// <summary>AI 预审判定无需人工审批（灰色，仅留档于日志频道，支持人工捞回转审）。</summary>
    DismissedByAi,

    /// <summary>等待管理员在审批频道点按钮处理。</summary>
    PendingReview,

    /// <summary>正在执行处罚步骤（防并发双击过渡态）。</summary>
    Executing,

    /// <summary>全部执行步骤已完成（终态）。</summary>
    Executed,

    /// <summary>部分步骤失败（橙色，支持复用同一 SequenceId 重试失败步骤）。</summary>
    PartialFailed,

    /// <summary>管理员判定误报/忽略（终态）。</summary>
    DismissedByStaff,

    /// <summary>已通过 /风控 撤销 回滚（终态）。</summary>
    Revoked,

    /// <summary>待人工审批超时未处理，系统自动关闭（终态，不计入违规账本）。</summary>
    Expired,
}

[JsonConverter(typeof(JsonStringEnumConverter<ModerationCaseSource>))]
public enum ModerationCaseSource
{
    AutoDetected,
    ManualCommand,
}

[JsonConverter(typeof(JsonStringEnumConverter<ExecutionStepStatus>))]
public enum ExecutionStepStatus
{
    Pending,
    Succeeded,
    SucceededWithWarning,
    Failed,
    Skipped,
}

[JsonConverter(typeof(JsonStringEnumConverter<TriageDecision>))]
public enum TriageDecision
{
    Escalate,
    Dismiss,
}

[JsonConverter(typeof(JsonStringEnumConverter<TriageConfidence>))]
public enum TriageConfidence
{
    High,
    Medium,
    Low,
}

/// <summary>证据消息快照（落盘保存，即使后续原消息被删仍可查阅）。</summary>
public sealed class EvidenceSnapshot
{
    public ulong MessageId { get; init; }
    public ulong ThreadId { get; init; }
    public ulong AuthorId { get; init; }
    public string AuthorDisplayName { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public string Content { get; init; } = string.Empty;
    public string? MediaSummary { get; init; }
    public DateTimeOffset? DeletedAt { get; init; }
    public int? LifeSeconds { get; init; }
    public DeleteActorKind DeleteActorKind { get; init; } = DeleteActorKind.Unknown;

    public EvidenceSnapshot Clone() => new()
    {
        MessageId = MessageId,
        ThreadId = ThreadId,
        AuthorId = AuthorId,
        AuthorDisplayName = AuthorDisplayName,
        CreatedAt = CreatedAt,
        Content = Content,
        MediaSummary = MediaSummary,
        DeletedAt = DeletedAt,
        LifeSeconds = LifeSeconds,
        DeleteActorKind = DeleteActorKind,
    };
}

/// <summary>MAGI 合议庭单个委员的初审与交锋意见记录。</summary>
public sealed class CouncilMemberOpinion
{
    public string Role { get; init; } = string.Empty;
    public TriageDecision Vote { get; init; }
    public TriageConfidence Confidence { get; init; }
    public bool AntiEvasionSuspected { get; init; }
    public bool ScriptSuspected { get; init; }
    public string OneLiner { get; init; } = string.Empty;
    public string Statement { get; init; } = string.Empty;
    public string Challenge { get; init; } = string.Empty;

    public TriageDecision? RevisedVote { get; set; }
    public TriageConfidence? RevisedConfidence { get; set; }
    public bool? RevisedAntiEvasionSuspected { get; set; }
    public bool? RevisedScriptSuspected { get; set; }
    public bool ChangedMind { get; set; }
    public string? Rebuttal { get; set; }
    public string? RevisedOneLiner { get; set; }

    public TriageDecision EffectiveVote => RevisedVote ?? Vote;
    public TriageConfidence EffectiveConfidence => RevisedConfidence ?? Confidence;
    public string EffectiveOneLiner => !string.IsNullOrWhiteSpace(RevisedOneLiner) ? RevisedOneLiner : OneLiner;

    public CouncilMemberOpinion Clone() => new()
    {
        Role = Role,
        Vote = Vote,
        Confidence = Confidence,
        AntiEvasionSuspected = AntiEvasionSuspected,
        ScriptSuspected = ScriptSuspected,
        OneLiner = OneLiner,
        Statement = Statement,
        Challenge = Challenge,
        RevisedVote = RevisedVote,
        RevisedConfidence = RevisedConfidence,
        RevisedAntiEvasionSuspected = RevisedAntiEvasionSuspected,
        RevisedScriptSuspected = RevisedScriptSuspected,
        ChangedMind = ChangedMind,
        Rebuttal = Rebuttal,
        RevisedOneLiner = RevisedOneLiner,
    };
}

/// <summary>R1 委员声明式发起、由代码从缓存同步拉取的补充查证记录。</summary>
public sealed class CouncilSupplementItem
{
    public string RequestedBy { get; init; } = string.Empty;
    public string Tool { get; init; } = string.Empty;
    public string TargetId { get; init; } = string.Empty;
    public string? AroundMessageId { get; init; }
    public string Reason { get; init; } = string.Empty;
    public int RowCount { get; init; }

    public CouncilSupplementItem Clone() => new()
    {
        RequestedBy = RequestedBy,
        Tool = Tool,
        TargetId = TargetId,
        AroundMessageId = AroundMessageId,
        Reason = Reason,
        RowCount = RowCount,
    };
}

/// <summary>MAGI 合议庭完整审理快照（用于主卡展示与「⚖️ 合议笔录」弹窗）。</summary>
public sealed class CouncilTranscript
{
    public string ModeLabel { get; init; } = "MAGI";
    public bool Debated { get; init; }
    public int FinalEscalateCount { get; init; }
    public int FinalDismissCount { get; init; }
    public List<string> ChangedMinds { get; init; } = [];
    public List<CouncilMemberOpinion> Members { get; init; } = [];
    public List<CouncilSupplementItem> Supplements { get; init; } = [];
    public string MinorityResponse { get; init; } = string.Empty;
    public long WallMilliseconds { get; init; }
    public int CallsCount { get; init; }
    public double CacheHitPercent { get; init; }

    public bool IsUnanimousEscalate => Members.Count == 3 && FinalEscalateCount == 3;

    public CouncilTranscript Clone() => new()
    {
        ModeLabel = ModeLabel,
        Debated = Debated,
        FinalEscalateCount = FinalEscalateCount,
        FinalDismissCount = FinalDismissCount,
        ChangedMinds = [.. ChangedMinds],
        Members = Members.Select(m => m.Clone()).ToList(),
        Supplements = Supplements.Select(s => s.Clone()).ToList(),
        MinorityResponse = MinorityResponse,
        WallMilliseconds = WallMilliseconds,
        CallsCount = CallsCount,
        CacheHitPercent = CacheHitPercent,
    };
}

/// <summary>AI 预审结果快照。</summary>
public sealed class TriageSnapshot
{
    public TriageDecision Decision { get; init; }
    public TriageConfidence Confidence { get; init; }
    public string Summary { get; init; } = string.Empty;
    public bool AntiEvasionSuspected { get; init; }
    public string? AntiEvasionNote { get; init; }
    /// <summary>是否明确疑似自动化脚本/固定秒删/规律轮巡（与一般反规避如双向互顶拆开，驱动脚本专属 3→4→6→8 跳级与档案）。</summary>
    public bool ScriptSuspected { get; init; }
    public CouncilTranscript? Council { get; init; }
    public bool AiFallback { get; init; }
    public string? FallbackReason { get; init; }
    public bool EscalatedDueToLowConfidence { get; init; }
    public int TurnsUsed { get; init; }
    public string? ToolTraceSummary { get; init; }
    public string? TokenSummary { get; init; }
    public DateTimeOffset CompletedAt { get; init; }

    public TriageSnapshot Clone() => new()
    {
        Decision = Decision,
        Confidence = Confidence,
        Summary = Summary,
        AntiEvasionSuspected = AntiEvasionSuspected,
        AntiEvasionNote = AntiEvasionNote,
        ScriptSuspected = ScriptSuspected,
        Council = Council?.Clone(),
        AiFallback = AiFallback,
        FallbackReason = FallbackReason,
        EscalatedDueToLowConfidence = EscalatedDueToLowConfidence,
        TurnsUsed = TurnsUsed,
        ToolTraceSummary = ToolTraceSummary,
        TokenSummary = TokenSummary,
        CompletedAt = CompletedAt,
    };
}

/// <summary>用户侧动作步骤（第 1 档 DM 提醒 / 第 2~6 档禁言）。</summary>
public sealed class UserExecutionStep
{
    public bool IsReminderOnly { get; set; }
    public int? TimeoutMinutes { get; set; }
    public DateTimeOffset? TimeoutUntil { get; set; }
    public bool DmFailed { get; set; }
    public ExecutionStepStatus Status { get; set; } = ExecutionStepStatus.Pending;
    public string? Detail { get; set; }

    public UserExecutionStep Clone() => new()
    {
        IsReminderOnly = IsReminderOnly,
        TimeoutMinutes = TimeoutMinutes,
        TimeoutUntil = TimeoutUntil,
        DmFailed = DmFailed,
        Status = Status,
        Detail = Detail,
    };
}

/// <summary>单条涉事帖子的 Archive RPC 执行步骤（固定确定性 SequenceId，支持断点重试）。</summary>
public sealed class ThreadExecutionStep
{
    public ulong ThreadId { get; init; }
    public ThreadEnforcementAction Action { get; set; }
    /// <summary>null 表示永久优先归档或永久锁帖。</summary>
    public int? DurationMinutes { get; set; }
    public string SequenceId { get; init; } = string.Empty;
    public ExecutionStepStatus Status { get; set; } = ExecutionStepStatus.Pending;
    public string? Detail { get; set; }

    public ThreadExecutionStep Clone() => new()
    {
        ThreadId = ThreadId,
        Action = Action,
        DurationMinutes = DurationMinutes,
        SequenceId = SequenceId,
        Status = Status,
        Detail = Detail,
    };
}

/// <summary>单据的执行计划与断点状态。</summary>
public sealed class CaseExecutionState
{
    public int AppliedTier { get; set; }
    public bool ApplyOpThreadPenalty { get; set; }
    /// <summary>是否为首次违规 + AI High 置信度触发的第 1 档自动执行。</summary>
    public bool AutoExecuted { get; set; }
    public string EffectiveReason { get; set; } = string.Empty;
    /// <summary>面向用户私信提醒的中性说明（留空时按触发规则自动生成，不泄露内部 AI 审单摘要）。</summary>
    public string? DmNoticeReason { get; set; }
    public string? CustomOverrideNote { get; set; }
    public UserExecutionStep UserStep { get; set; } = new();
    public List<ThreadExecutionStep> ThreadSteps { get; set; } = [];
    public int? LedgerRecordId { get; set; }
    public int? ScriptPenaltyRecordId { get; set; }
    public bool PublicitySent { get; set; }
    public string? PublicityError { get; set; }

    public CaseExecutionState Clone() => new()
    {
        AppliedTier = AppliedTier,
        ApplyOpThreadPenalty = ApplyOpThreadPenalty,
        AutoExecuted = AutoExecuted,
        EffectiveReason = EffectiveReason,
        DmNoticeReason = DmNoticeReason,
        CustomOverrideNote = CustomOverrideNote,
        UserStep = UserStep.Clone(),
        ThreadSteps = ThreadSteps.Select(s => s.Clone()).ToList(),
        LedgerRecordId = LedgerRecordId,
        ScriptPenaltyRecordId = ScriptPenaltyRecordId,
        PublicitySent = PublicitySent,
        PublicityError = PublicityError,
    };
}

/// <summary>单据全生命周期的操作审计日志条目。</summary>
public sealed class CaseOperationLog
{
    public DateTimeOffset Timestamp { get; init; }
    /// <summary>0 表示系统/AI 自动流转，非 0 表示管理员 Discord 用户 ID。</summary>
    public ulong ActorId { get; init; }
    public string Action { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;

    /// <summary>连续同类操作在落盘时折叠后的重复次数（1 表示单次未折叠）。</summary>
    public int RepeatCount { get; init; } = 1;

    public CaseOperationLog Clone() => new()
    {
        Timestamp = Timestamp,
        ActorId = ActorId,
        Action = Action,
        Detail = Detail,
        RepeatCount = RepeatCount,
    };
}

/// <summary>按规则拆分存储的触发摘要，避免合并新触发时重复拼接同一规则的文案。</summary>
public sealed class RuleTriggerSummary
{
    public ModerationRuleKind Rule { get; init; }
    public string Summary { get; set; } = string.Empty;

    public RuleTriggerSummary Clone() => new()
    {
        Rule = Rule,
        Summary = Summary,
    };
}

/// <summary>持久化风控审计单据（类 TicketData，重启后旧卡片按钮依然可处理）。</summary>
public sealed class ModerationCase
{
    public int CaseId { get; init; }
    public ulong GuildId { get; init; }
    public ulong TargetUserId { get; init; }
    public string TargetDisplayName { get; init; } = string.Empty;
    public bool IsOpViolation { get; set; }
    public ModerationCaseSource Source { get; init; }
    public ModerationCaseStatus Status { get; set; }

    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset LastUpdatedAt { get; set; }
    /// <summary>首次进入已执行 / 部分失败 / 误报忽略的时间（用于锚定 10 分钟同事件合并窗口，防止合并刷新无限续期）。</summary>
    public DateTimeOffset? ClosedAt { get; set; }
    /// <summary>进入 PendingReview 待审态的时间（建单或人工捞回时设定，合并新证据不刷新，用于固定超时倒计时）。</summary>
    public DateTimeOffset? PendingReviewSince { get; set; }

    public List<ModerationRuleKind> TriggeredRules { get; set; } = [];
    public string TriggerSummary { get; set; } = string.Empty;
    /// <summary>按规则维护的最新触发摘要，用于合并触发时去重与重建 <see cref="TriggerSummary"/>。</summary>
    public List<RuleTriggerSummary> TriggerSummaries { get; set; } = [];
    public List<ulong> InvolvedThreadIds { get; set; } = [];
    public List<EvidenceSnapshot> EvidenceSnapshots { get; set; } = [];

    public TriageSnapshot? Triage { get; set; }

    // 频道与消息定位快照（防后续配置变更找不回旧卡片）
    public ulong ReviewChannelId { get; set; }
    public ulong ReviewMessageId { get; set; }
    /// <summary>AI 驳回（Dismiss）后发往管理审批频道的极简跳转短卡片消息 ID。</summary>
    public ulong ReviewDismissNoticeMessageId { get; set; }
    public ulong AuditLogChannelId { get; set; }
    public ulong AuditLogMessageId { get; set; }
    public ulong PublicityChannelId { get; set; }
    public ulong PublicityMessageId { get; set; }
    public ulong AppealChannelId { get; set; }

    public CaseExecutionState? Execution { get; set; }
    public List<CaseOperationLog> OperationLogs { get; set; } = [];

    /// <summary>
    /// 是否为疑似脚本案件：AI 成功完成研判时以 <see cref="TriageSnapshot.ScriptSuspected"/> 为准；
    /// 尚未研判或 AI 降级时回落到是否命中 <see cref="ModerationRuleKind.ScriptPatternSuspected"/>。
    /// </summary>
    public bool IsScriptCase() => Triage is { AiFallback: false }
        ? Triage.ScriptSuspected
        : TriggeredRules.Contains(ModerationRuleKind.ScriptPatternSuspected);

    /// <summary>获取待审超时计时起点（兼容旧落盘数据：缺失时回落到 <see cref="CreatedAt"/>）。</summary>
    public DateTimeOffset GetPendingReviewStartTime() => PendingReviewSince ?? CreatedAt;

    public static string FormatId(int caseId) => $"Mod-{caseId:D5}";

    public override string ToString() => FormatId(CaseId);

    public ModerationCase Clone() => new()
    {
        CaseId = CaseId,
        GuildId = GuildId,
        TargetUserId = TargetUserId,
        TargetDisplayName = TargetDisplayName,
        IsOpViolation = IsOpViolation,
        Source = Source,
        Status = Status,
        CreatedAt = CreatedAt,
        LastUpdatedAt = LastUpdatedAt,
        ClosedAt = ClosedAt,
        PendingReviewSince = PendingReviewSince,
        TriggeredRules = [.. TriggeredRules],
        TriggerSummary = TriggerSummary,
        TriggerSummaries = TriggerSummaries.Select(s => s.Clone()).ToList(),
        InvolvedThreadIds = [.. InvolvedThreadIds],
        EvidenceSnapshots = EvidenceSnapshots.Select(e => e.Clone()).ToList(),
        Triage = Triage?.Clone(),
        ReviewChannelId = ReviewChannelId,
        ReviewMessageId = ReviewMessageId,
        ReviewDismissNoticeMessageId = ReviewDismissNoticeMessageId,
        AuditLogChannelId = AuditLogChannelId,
        AuditLogMessageId = AuditLogMessageId,
        PublicityChannelId = PublicityChannelId,
        PublicityMessageId = PublicityMessageId,
        AppealChannelId = AppealChannelId,
        Execution = Execution?.Clone(),
        OperationLogs = OperationLogs.Select(l => l.Clone()).ToList(),
    };
}

/// <summary>离线分析/快照导出使用的单据集合格式；运行时存储为每张单据独立 JSON 文件。</summary>
public sealed class ModerationCaseDocument
{
    public int SchemaVersion { get; set; } = 1;
    public int NextCaseId { get; set; } = 1;
    public List<ModerationCase> Cases { get; set; } = [];
}
