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

    /// <summary>是否观察到明显反规避特征（刻意卡字数、凑废话打卡、发后秒删等）。</summary>
    public bool AntiEvasionSuspected { get; init; }

    /// <summary>反规避特征简短说明（无则为 null）。</summary>
    public string? AntiEvasionNote { get; init; }

    /// <summary>AI 圈定的涉事帖子 ID 列表（服务端会与真实缓存做白名单校验）。</summary>
    public List<ulong> InvolvedThreadIds { get; init; } = [];

    /// <summary>AI 圈定的关键证据消息 ID 列表（服务端会与真实缓存做白名单校验）。</summary>
    public List<ulong> KeyEvidenceMessageIds { get; init; } = [];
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
    int? LifeSeconds,
    string? DeleteActor);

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
    int ConfirmedGhostBumps24h,
    IReadOnlyList<ToolMessageItem> Messages);

public sealed record GetThreadMetaResult(
    bool Found,
    ulong ThreadId,
    ulong ForumChannelId,
    string? ForumName,
    string? Title,
    ulong OwnerId,
    string? CreatedAtUtc);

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
