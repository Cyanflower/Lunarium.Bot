namespace Lunarium.Bot.Moderation.Model;

/// <summary>
/// 独立永久留存的疑似脚本处罚记录（不随常规 7 天滑窗自动清零，仅支持显式软撤销）。
/// </summary>
public sealed class ScriptPenaltyRecord
{
    public int RecordId { get; init; }
    public int? CaseId { get; init; }
    public int? LedgerRecordId { get; init; }
    public ulong GuildId { get; init; }
    public ulong UserId { get; init; }
    public DateTimeOffset ExecutedAt { get; init; }
    public int AppliedTier { get; init; }
    public ModerationRuleKind PrimaryRule { get; init; }
    public string Reason { get; init; } = string.Empty;
    public ulong ActorId { get; init; }

    public bool IsRevoked { get; set; }
    public ulong? RevokedBy { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokeReason { get; set; }

    public static string FormatId(int recordId) => $"SP-{recordId:D5}";

    public ScriptPenaltyRecord Clone() => new()
    {
        RecordId = RecordId,
        CaseId = CaseId,
        LedgerRecordId = LedgerRecordId,
        GuildId = GuildId,
        UserId = UserId,
        ExecutedAt = ExecutedAt,
        AppliedTier = AppliedTier,
        PrimaryRule = PrimaryRule,
        Reason = Reason,
        ActorId = ActorId,
        IsRevoked = IsRevoked,
        RevokedBy = RevokedBy,
        RevokedAt = RevokedAt,
        RevokeReason = RevokeReason,
    };
}

public sealed class UserScriptPenaltyBucket
{
    public ulong UserId { get; set; }
    public List<ScriptPenaltyRecord> Records { get; set; } = [];
}

public sealed class GuildScriptPenaltyBucket
{
    public ulong GuildId { get; set; }
    public List<UserScriptPenaltyBucket> Users { get; set; } = [];
}

public sealed class ScriptPenaltyDocument
{
    public int SchemaVersion { get; set; } = 1;
    public int NextRecordId { get; set; } = 1;
    public List<GuildScriptPenaltyBucket> Guilds { get; set; } = [];
}

/// <summary>用户当前的永久脚本处罚档案摘要。</summary>
public sealed record ScriptPenaltyStatus
{
    public required int ActiveRecordCount { get; init; }
    public required int MaxEffectiveTier { get; init; }
    public int? LastEffectiveTier { get; init; }
    public DateTimeOffset? LastPenaltyAt { get; init; }
    public required IReadOnlyList<ScriptPenaltyRecord> ActiveRecords { get; init; }
    public required IReadOnlyList<ScriptPenaltyRecord> RecentRecords { get; init; }
}
