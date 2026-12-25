using System.Text.Json.Serialization;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Model;

/// <summary>被监控 Bot 的生命周期健康状态（JSON 序列化为字符串）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BotHealthStatus>))]
public enum BotHealthStatus
{
    Online,
    Degraded,
    Restarting,
    Offline,
    Stopped,
    DuplicateConflict
}

/// <summary>告警事件类型。</summary>
public enum MonitorAlertKind
{
    BotOffline,
    BotRecovered,
    BotStoppedByOperator,
    DuplicateBotConflict,
    JobStuck,
    JobStuckRecovered,
    JobMissed,
    JobMissedRecovered,
    JobFailed,
    JobFailedRecovered,
    IncidentTriggered,
    IncidentResolved
}

/// <summary>持久化注册表根文档（由 <c>DocumentStore</c> 管理，不含非字符串字典键）。</summary>
public sealed class MonitorRegistryDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<GuildDashboardBinding> GuildDashboards { get; set; } = [];
    public List<BotRegistryEntry> Bots { get; set; } = [];
}

/// <summary>单个附属监控面板的消息绑定（主键 <c>BotId::PanelId</c>）。</summary>
public sealed class PanelMessageBinding
{
    public string PanelKey { get; set; } = string.Empty;
    public ulong MessageId { get; set; }

    public static string BuildPanelKey(string botId, string panelId) => $"{botId}::{panelId}";
}

/// <summary>单个服务器的展示板消息绑定（宿主机面板 + 附属监控面板 + 分页 Bot 汇总消息）。</summary>
public sealed class GuildDashboardBinding
{
    public ulong GuildId { get; set; }
    public ulong ChannelId { get; set; }
    public ulong SystemMessageId { get; set; }
    public List<PanelMessageBinding> PanelMessages { get; set; } = [];
    public List<ulong> BotListMessageIds { get; set; } = [];
}

/// <summary>单个附属监控面板的最新运行态快照。</summary>
public sealed record PanelSnapshot(
    string PanelKey,
    string BotId,
    string PanelId,
    string Title,
    PanelStatusLevel StatusLevel,
    string? Description,
    IReadOnlyList<PanelFieldSpec> Fields,
    DateTimeOffset UpdatedAt,
    DateTimeOffset ReceivedAt);

/// <summary>单个已发现 Bot 的持久化元数据。</summary>
public sealed class BotRegistryEntry
{
    public string BotId { get; set; } = string.Empty;
    public string BinName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string StartupId { get; set; } = string.Empty;
    public int LastPid { get; set; }
    public string? SystemdUnit { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public BotHealthStatus LastKnownStatus { get; set; } = BotHealthStatus.Offline;
    public DateTimeOffset? MutedUntil { get; set; }
    public List<BotCardBinding> CardMessages { get; set; } = [];
    public List<JobRegistrationSpec> KnownJobs { get; set; } = [];
}

/// <summary>单个 Bot 在某一服务器展示板频道内的固定卡片消息绑定。</summary>
public sealed class BotCardBinding
{
    public ulong GuildId { get; set; }
    public ulong ChannelId { get; set; }
    public ulong MessageId { get; set; }
}

/// <summary>最近一次心跳的不可变快照。</summary>
public sealed record HeartbeatSnapshot(
    string ConnectionState,
    int LatencyMs,
    long WorkingSetBytes,
    long GcHeapBytes,
    int ThreadCount,
    DateTimeOffset SentAt,
    DateTimeOffset ReceivedAt);

/// <summary>单次 Job 执行完成后的历史记录（存入环形缓冲）。</summary>
public sealed record JobHistoryRecord(
    string JobId,
    string ExecId,
    string DisplayName,
    DateTimeOffset? StartedAt,
    DateTimeOffset FinishedAt,
    long DurationMs,
    bool Success,
    bool Important,
    string? FormatInfo,
    string? ErrorMessage);

/// <summary>单个 Job 的当前运行态快照。</summary>
public sealed record JobStateSnapshot(
    string JobId,
    string DisplayName,
    bool IsExecuting,
    string? CurrentExecId,
    DateTimeOffset? CurrentStartedAt,
    DateTimeOffset? CurrentDeadlineAt,
    DateTimeOffset? LastFinishedAt,
    long? LastDurationMs,
    bool? LastSuccess,
    bool LastImportant,
    string? LastFormatInfo,
    string? LastErrorMessage,
    DateTimeOffset? NextExpectedStartAt,
    bool IsStuck,
    bool IsMissed);

/// <summary>活跃（尚未恢复）的 Incident 快照。</summary>
public sealed record ActiveIncidentSnapshot(
    string DedupeKey,
    string Category,
    IncidentSeverity Severity,
    string Title,
    string? Detail,
    DateTimeOffset FirstOccurredAt,
    DateTimeOffset LastOccurredAt,
    int OccurrenceCount,
    int SuppressedCount);

/// <summary>Incident 历史记录（存入环形缓冲）。</summary>
public sealed record IncidentHistoryRecord(
    string Category,
    IncidentSeverity Severity,
    string Title,
    string? Detail,
    string? DedupeKey,
    bool Resolved,
    DateTimeOffset OccurredAt);

/// <summary>单个被监控 Bot 的完整运行态只读快照（供展示板、按钮与命令使用）。</summary>
public sealed record BotRuntimeSnapshot(
    string BotId,
    string BinName,
    string Version,
    string StartupId,
    int Pid,
    string? SystemdUnit,
    DateTimeOffset? StartedAt,
    DateTimeOffset? LastHeartbeatAt,
    BotHealthStatus Status,
    int RestartCount,
    DateTimeOffset? MutedUntil,
    string? DuplicateConflictWarning,
    HeartbeatSnapshot? LatestHeartbeat,
    IReadOnlyList<JobStateSnapshot> Jobs,
    IReadOnlyList<JobHistoryRecord> JobHistory,
    IReadOnlyList<ActiveIncidentSnapshot> ActiveIncidents,
    IReadOnlyList<IncidentHistoryRecord> IncidentHistory,
    IReadOnlyList<BotCardBinding> CardMessages);

/// <summary>供告警推送器消费的标准化告警事件。</summary>
public sealed record MonitorAlertEvent(
    MonitorAlertKind Kind,
    string BotId,
    string BinName,
    string? SystemdUnit,
    int Pid,
    IncidentSeverity Severity,
    bool IsRecovery,
    string Title,
    string? Detail,
    DateTimeOffset OccurredAt,
    TimeSpan? DowntimeDuration = null,
    int SuppressedCount = 0);
