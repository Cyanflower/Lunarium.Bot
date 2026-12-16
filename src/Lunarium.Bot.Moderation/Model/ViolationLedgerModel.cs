namespace Lunarium.Bot.Moderation.Model;

/// <summary>单条已生效的违规处罚记录（支持软撤销，保留完整审计历史）。</summary>
public sealed class ViolationRecord
{
    public int RecordId { get; init; }
    public int? CaseId { get; init; }
    public ulong GuildId { get; init; }
    public ulong UserId { get; init; }
    public DateTimeOffset ExecutedAt { get; init; }
    public int EffectiveTier { get; init; }
    public ModerationRuleKind PrimaryRule { get; init; }
    public bool IsOpViolation { get; init; }
    public string Reason { get; init; } = string.Empty;
    public ulong ActorId { get; init; }
    public int? TimeoutMinutes { get; init; }
    public string? ThreadActionsSummary { get; init; }

    public bool IsRevoked { get; set; }
    public ulong? RevokedBy { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokeReason { get; set; }

    public static string FormatId(int recordId) => $"V-{recordId:D5}";

    public ViolationRecord Clone() => new()
    {
        RecordId = RecordId,
        CaseId = CaseId,
        GuildId = GuildId,
        UserId = UserId,
        ExecutedAt = ExecutedAt,
        EffectiveTier = EffectiveTier,
        PrimaryRule = PrimaryRule,
        IsOpViolation = IsOpViolation,
        Reason = Reason,
        ActorId = ActorId,
        TimeoutMinutes = TimeoutMinutes,
        ThreadActionsSummary = ThreadActionsSummary,
        IsRevoked = IsRevoked,
        RevokedBy = RevokedBy,
        RevokedAt = RevokedAt,
        RevokeReason = RevokeReason,
    };
}

/// <summary>管理员手工清零某用户违规计数的留痕。</summary>
public sealed class UserLedgerReset
{
    public DateTimeOffset ResetAt { get; init; }
    public ulong ActorId { get; init; }
    public string Reason { get; init; } = string.Empty;

    public UserLedgerReset Clone() => new()
    {
        ResetAt = ResetAt,
        ActorId = ActorId,
        Reason = Reason,
    };
}

public sealed class UserViolationBucket
{
    public ulong UserId { get; set; }
    public UserLedgerReset? LastManualReset { get; set; }
    public List<ViolationRecord> Records { get; set; } = [];
}

public sealed class GuildViolationBucket
{
    public ulong GuildId { get; set; }
    public List<UserViolationBucket> Users { get; set; } = [];
}

public sealed class ViolationLedgerDocument
{
    public int SchemaVersion { get; set; } = 1;
    public int NextRecordId { get; set; } = 1;
    public List<GuildViolationBucket> Guilds { get; set; } = [];
}

/// <summary>实时计算的用户有效违规状态（基于 7 天连续无新违规自动清零规则）。</summary>
public sealed record UserViolationStatus
{
    public required int ActiveStreakCount { get; init; }
    public required int RecommendedTier { get; init; }
    public int? LastEffectiveTier { get; init; }
    public DateTimeOffset? LastViolationAt { get; init; }
    public DateTimeOffset? ResetsAt { get; init; }
    public UserLedgerReset? LastManualReset { get; init; }
    public required IReadOnlyList<ViolationRecord> ActiveRecords { get; init; }
    public required IReadOnlyList<ViolationRecord> RecentRecords { get; init; }
}
