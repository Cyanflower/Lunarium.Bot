using System.Text.Json.Serialization;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Triage;

/// <summary>LLM 预审 Agent 的最终结构化裁决输出。</summary>
public sealed record TriageVerdict
{
    /// <summary><c>Escalate</c> 上报管理员审批；<c>Dismiss</c> 确认为正常互动/误报并放行。</summary>
    public required TriageDecision Decision { get; init; }

    /// <summary>置信度：<c>High</c> / <c>Medium</c> / <c>Low</c>（若 Dismiss 且为 Low，服务端强制转 Escalate）。</summary>
    public required TriageConfidence Confidence { get; init; }

    /// <summary>给管理员看的简明现场调查结论（中文，不超过 300 字）。</summary>
    public required string Summary { get; init; }

    /// <summary>是否观察到明显反规避特征（刻意卡字数、凑废话打卡、双向互顶、发后秒删等）。</summary>
    public bool AntiEvasionSuspected { get; init; }

    /// <summary>是否明确疑似自动化脚本/固定秒删/规律轮巡（不含非脚本双向互顶，驱动脚本专属 3→4→6→8 跳级与档案）。</summary>
    public bool ScriptSuspected { get; init; }

    /// <summary>反规避特征简短说明（无则为 null）。</summary>
    public string? AntiEvasionNote { get; init; }

    /// <summary>AI 圈定的涉事帖子 ID 列表（服务端会与真实缓存做白名单校验）。</summary>
    public List<ulong> InvolvedThreadIds { get; init; } = [];

    /// <summary>AI 圈定的关键证据消息 ID 列表（服务端会与真实缓存做白名单校验）。</summary>
    public List<ulong> KeyEvidenceMessageIds { get; init; } = [];
}

// ─────────────────────── MAGI 合议庭 JSON 协议 DTO ───────────────────────

internal sealed record MagiEvidenceRequest
{
    [JsonPropertyName("tool")]
    public string Tool { get; init; } = string.Empty;

    [JsonPropertyName("target_id")]
    public string TargetId { get; init; } = string.Empty;

    [JsonPropertyName("around_message_id")]
    public string? AroundMessageId { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

internal sealed record MagiMemberR1Output
{
    [JsonPropertyName("vote")]
    public required TriageDecision Vote { get; init; }

    [JsonPropertyName("confidence")]
    public required TriageConfidence Confidence { get; init; }

    [JsonPropertyName("anti_evasion_suspected")]
    public bool AntiEvasionSuspected { get; init; }

    [JsonPropertyName("script_suspected")]
    public bool ScriptSuspected { get; init; }

    [JsonPropertyName("one_liner")]
    public required string OneLiner { get; init; }

    [JsonPropertyName("statement")]
    public required string Statement { get; init; }

    [JsonPropertyName("challenge")]
    public string? Challenge { get; init; }

    [JsonPropertyName("evidence_requests")]
    public List<MagiEvidenceRequest>? EvidenceRequests { get; init; }
}

internal sealed record MagiMemberR2Output
{
    [JsonPropertyName("revised_vote")]
    public required TriageDecision RevisedVote { get; init; }

    [JsonPropertyName("revised_confidence")]
    public required TriageConfidence RevisedConfidence { get; init; }

    [JsonPropertyName("anti_evasion_suspected")]
    public bool AntiEvasionSuspected { get; init; }

    [JsonPropertyName("script_suspected")]
    public bool ScriptSuspected { get; init; }

    [JsonPropertyName("changed_mind")]
    public bool ChangedMind { get; init; }

    [JsonPropertyName("rebuttal")]
    public required string Rebuttal { get; init; }

    [JsonPropertyName("revised_one_liner")]
    public required string RevisedOneLiner { get; init; }
}

internal sealed record MagiSolomonOutput
{
    [JsonPropertyName("decision")]
    public required TriageDecision Decision { get; init; }

    [JsonPropertyName("confidence")]
    public required TriageConfidence Confidence { get; init; }

    [JsonPropertyName("anti_evasion_suspected")]
    public bool AntiEvasionSuspected { get; init; }

    [JsonPropertyName("script_suspected")]
    public bool ScriptSuspected { get; init; }

    [JsonPropertyName("anti_evasion_note")]
    public string? AntiEvasionNote { get; init; }

    [JsonPropertyName("summary")]
    public required string Summary { get; init; }

    [JsonPropertyName("minority_response")]
    public string? MinorityResponse { get; init; }
}

// ─────────────────────── Agent 只读工具入参 / 出参 ───────────────────────

public sealed record GetThreadContextArgs(
    [property: JsonPropertyName("thread_id")] ulong ThreadId,
    [property: JsonPropertyName("around_message_id")] ulong? AroundMessageId = null,
    [property: JsonPropertyName("limit")] int? Limit = null);

public sealed record GetUserRecentMessagesArgs(
    [property: JsonPropertyName("user_id")] ulong UserId,
    [property: JsonPropertyName("window_hours")] int? WindowHours = null,
    [property: JsonPropertyName("thread_id")] ulong? ThreadId = null,
    [property: JsonPropertyName("limit")] int? Limit = null);

public sealed record GetThreadMetaArgs(
    [property: JsonPropertyName("thread_id")] ulong ThreadId);

public sealed record GetUserViolationHistoryArgs(
    [property: JsonPropertyName("user_id")] ulong UserId);

public sealed record ToolMessageItem(
    ulong MessageId,
    ulong ThreadId,
    ulong ThreadOwnerId,
    string? ForumName,
    int? ThreadAgeDays,
    bool? IsNewThread,
    ulong AuthorId,
    string RoleTag,
    string CreatedAtUtc,
    string Content,
    int VisibleChars,
    bool HasSubstantiveMedia,
    string? MediaSummary,
    bool IsReplyToOther,
    bool IsEffectiveLowInfo,
    bool IsDeleted,
    double? LifeSeconds,
    string? DeleteActor);

/// <summary>基于缓存的确定性活动计数汇总（供 AI 直接引用，避免手算偏差）。</summary>
public sealed record ToolActivitySummary(
    int OwnThreadMessages,
    int OwnThreadLowInfoNonReply,
    int OwnThreadDeleted,
    int OtherThreadMessages,
    int OtherThreadLowInfoNonReply,
    int OtherThreadDeleted,
    int ReplyExemptMessages,
    IReadOnlyList<double> OwnDeleteLifeSeconds,
    IReadOnlyList<double> OtherDeleteLifeSeconds);

/// <summary>按目标帖子 OP 聚合的贴主集中度条目（识别定向批量帮顶单一作者）。</summary>
public sealed record ToolOwnerConcentrationItem(
    ulong OwnerId,
    bool IsSelf,
    int DistinctThreads,
    int TotalMessages,
    int LowInfoNonReplyCount,
    int DeletedCount);

/// <summary>检测到嫌疑人与另一位 OP 存在双向互顶信号（Strength=High 才可作为直接升级依据）。</summary>
public sealed record ToolMutualBumpSignal(
    ulong PartnerUserId,
    int SuspectLowInfoThreadsInPartner,
    int PartnerLowInfoThreadsInSuspect,
    int PartnerTotalMessagesInSuspect,
    int SuspectLowInfoMessagesInPartner,
    int PartnerLowInfoMessagesInSuspect,
    string Strength);

/// <summary>同帖多次低信息量发言的等间隔周期节律信号（识别疑似自动化定时顶帖脚本）。</summary>
public sealed record ToolPeriodicIntervalSignal(
    ulong ThreadId,
    ulong ThreadOwnerId,
    int MessageCount,
    IReadOnlyList<int> IntervalSeconds,
    int SpreadSeconds,
    bool HighlyRegular);

/// <summary>
/// 基于缓存计算的疑似自动化脚本/机械操作线索提示（仅供 AI 结合文案与上下文核实，不强制定罪）。
/// </summary>
public sealed record ToolScriptSignal(
    string Kind,
    string Strength,
    string Hint);

public sealed record GetThreadContextResult(
    ulong ThreadId,
    string? ForumName,
    string? Title,
    ulong OwnerId,
    int MessageCount,
    IReadOnlyList<ToolMessageItem> Messages);

public sealed record GetUserRecentMessagesResult(
    ulong UserId,
    int WindowHours,
    int TotalMessages,
    int DistinctThreads,
    bool StatsTruncated,
    ToolActivitySummary ActivitySummary,
    IReadOnlyList<ToolOwnerConcentrationItem> OwnerBreakdown,
    IReadOnlyList<ToolMutualBumpSignal> MutualBumpSignals,
    IReadOnlyList<ToolPeriodicIntervalSignal> PeriodicIntervalSignals,
    IReadOnlyList<ToolScriptSignal> ScriptSuspectSignals,
    IReadOnlyList<ToolMessageItem> Messages);

public sealed record GetThreadMetaResult(
    bool Found,
    ulong ThreadId,
    ulong ForumChannelId,
    ulong CategoryId,
    string? ForumName,
    string? Title,
    ulong OwnerId,
    string? CreatedAtUtc,
    int ThreadAgeDays,
    bool IsNewThread);

public sealed record ToolViolationRecordItem(
    string RecordId,
    string ExecutedAtUtc,
    int EffectiveTier,
    string Rule,
    bool IsOpViolation,
    string Reason,
    bool IsRevoked);

public sealed record GetUserViolationHistoryResult(
    ulong UserId,
    int ActiveStreakCount,
    int RecommendedTier,
    int? LastEffectiveTier,
    string? ResetsAtUtc,
    IReadOnlyList<ToolViolationRecordItem> RecentRecords);
