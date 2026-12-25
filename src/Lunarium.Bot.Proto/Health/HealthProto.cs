using System.Text.Json.Serialization;

namespace Lunarium.Bot.Proto.Health;

/// <summary>Incident 严重等级（JSON 序列化为字符串；数值直接对应 <c>P{(int)severity}</c>，越小越严重）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IncidentSeverity>))]
public enum IncidentSeverity
{
    Critical = 0,
    Error = 1,
    Warning = 2,
    Info = 3
}

/// <summary>Bot 注册时附带的初始已知周期任务声明。</summary>
public sealed record JobRegistrationSpec
{
    /// <summary>任务唯一标识（同一 Bot 内唯一）。</summary>
    public required string JobId { get; init; }

    /// <summary>用于展示板的可读名称（可选，缺省回落为 <see cref="JobId"/>）。</summary>
    public string? DisplayName { get; init; }

    /// <summary>首次预期启动时间（UTC）；<c>null</c> 表示非周期触发任务。</summary>
    public DateTimeOffset? NextExpectedStartAt { get; init; }

    /// <summary>漏调度容忍宽限时间（秒，默认 120）。</summary>
    public int GracePeriodSeconds { get; init; } = 120;
}

/// <summary>注册请求（<see cref="HealthProtoRoutes.Register"/>）。</summary>
public sealed record BotRegisterRequest
{
    /// <summary>稳定逻辑身份主键（默认等于 <see cref="BinName"/>，多实例时由配置覆写）。</summary>
    public required string BotId { get; init; }

    /// <summary>程序集/二进制名称（如 <c>Lunarium.Bot.Ticket</c>）。</summary>
    public required string BinName { get; init; }

    /// <summary>版本标识（默认取 <c>BuildInfo.Commit</c>）。</summary>
    public required string Version { get; init; }

    /// <summary>进程生命周期唯一 ID（启动时生成一次 NanoId，重注册不变）。</summary>
    public required string StartupId { get; init; }

    /// <summary>进程 PID（用于本机 <c>/proc</c> 核验与双开检测）。</summary>
    public required int Pid { get; init; }

    /// <summary>进程启动时间（UTC）。</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>关联的用户级 systemd unit 名（如 <c>lunariumbot-ticket.service</c>，非 systemd 环境为 <c>null</c>）。</summary>
    public string? SystemdUnit { get; init; }

    /// <summary>可选：注册时已知的初始周期任务清单。</summary>
    public List<JobRegistrationSpec>? InitialJobs { get; init; }
}

/// <summary>注册响应（<see cref="HealthProtoRoutes.Register"/>）。</summary>
public sealed record BotRegisterResponse
{
    /// <summary>是否注册成功。</summary>
    public bool Success { get; init; }

    /// <summary>Monitor 分配的运行实例令牌（后续心跳/Job/Incident 必须携带）。</summary>
    public string AllocRunId { get; init; } = string.Empty;

    /// <summary>服务端下发的心跳上报间隔（秒）。</summary>
    public int HeartbeatIntervalSeconds { get; init; } = 15;

    /// <summary>服务端判定的心跳超时阈值（秒）。</summary>
    public int HeartbeatTimeoutSeconds { get; init; } = 45;

    /// <summary>是否检测到同 <see cref="BotRegisterRequest.BotId"/> 的旧 PID 仍存活（双开冲突）。</summary>
    public bool DuplicateConflict { get; init; }

    /// <summary>可选警告说明（如双开冲突提示或字段截断说明）。</summary>
    public string? Warning { get; init; }
}

/// <summary>心跳上报请求（<see cref="HealthProtoRoutes.Heartbeat"/>）。</summary>
public sealed record HeartbeatRequest
{
    public required string RunId { get; init; }

    /// <summary>Discord 网关连接状态（如 <c>Connected</c> / <c>Connecting</c> / <c>Disconnected</c>）。</summary>
    public required string ConnectionState { get; init; }

    /// <summary>Discord 网关往返延迟（毫秒）。</summary>
    public int LatencyMs { get; init; }

    /// <summary>进程工作集内存（字节）。</summary>
    public long WorkingSetBytes { get; init; }

    /// <summary>托管 GC 堆总大小（字节）。</summary>
    public long GcHeapBytes { get; init; }

    /// <summary>进程当前线程数。</summary>
    public int ThreadCount { get; init; }

    /// <summary>客户端采集时间（UTC）。</summary>
    public DateTimeOffset SentAt { get; init; }
}

/// <summary>任务开始上报请求（<see cref="HealthProtoRoutes.JobStart"/>）。</summary>
public sealed record JobStartRequest
{
    public required string RunId { get; init; }
    public required string JobId { get; init; }

    /// <summary>单次执行的唯一 ID（NanoId，用于与 <see cref="JobFinishRequest"/> 配对）。</summary>
    public required string ExecId { get; init; }

    public string? DisplayName { get; init; }
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>单次执行超时截止时间（UTC）；<c>null</c> 表示不检测执行卡死。</summary>
    public DateTimeOffset? DeadlineAt { get; init; }

    /// <summary>执行超时宽限时间（秒，默认 120）。</summary>
    public int GracePeriodSeconds { get; init; } = 120;

    public string? StartMessage { get; init; }
}

/// <summary>任务完成上报请求（<see cref="HealthProtoRoutes.JobFinish"/>）。</summary>
public sealed record JobFinishRequest
{
    public required string RunId { get; init; }
    public required string JobId { get; init; }
    public required string ExecId { get; init; }

    public required DateTimeOffset FinishedAt { get; init; }
    public long DurationMs { get; init; }
    public bool Success { get; init; }

    /// <summary>为 <c>true</c> 且失败时按高优告警处理（可触发 @ 维护者 / 私信）。</summary>
    public bool Important { get; init; }

    /// <summary>由 Bot 侧预格式化的简洁摘要（用于展示板显示）。</summary>
    public string? FormatInfo { get; init; }

    /// <summary>失败时的错误摘要（成功时为 <c>null</c>）。</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>下次预期启动时间（UTC）；<c>null</c> 表示非周期任务，不检测漏调度。</summary>
    public DateTimeOffset? NextExpectedStartAt { get; init; }

    /// <summary>下次漏调度宽限时间（秒，默认 120）。</summary>
    public int GracePeriodSeconds { get; init; } = 120;
}

/// <summary>非 Job 类运行期事件/故障上报请求（<see cref="HealthProtoRoutes.Incident"/>）。</summary>
public sealed record IncidentReportRequest
{
    public required string RunId { get; init; }

    /// <summary>故障分类（如 <c>AI</c> / <c>DB</c> / <c>Discord</c> / <c>Rpc</c>）。</summary>
    public required string Category { get; init; }

    public required IncidentSeverity Severity { get; init; }
    public required string Title { get; init; }
    public string? Detail { get; init; }

    /// <summary>可选去重键；相同 Bot + DedupeKey 在冷却窗口内合并计数，不重复轰炸。</summary>
    public string? DedupeKey { get; init; }

    /// <summary>为 <c>true</c> 时表示对应 <see cref="DedupeKey"/> 的故障已恢复。</summary>
    public bool Resolved { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }
}

/// <summary>优雅停机报备请求（<see cref="HealthProtoRoutes.Shutdown"/>）。</summary>
public sealed record BotShutdownRequest
{
    public required string RunId { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset SentAt { get; init; }
}

/// <summary>通用附属监控面板状态等级（JSON 序列化为字符串）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PanelStatusLevel>))]
public enum PanelStatusLevel
{
    Ok = 0,
    Degraded = 1,
    Critical = 2,
    Info = 3
}

/// <summary>通用附属监控面板的单个字段（对应 Embed Field）。</summary>
public sealed record PanelFieldSpec
{
    public required string Name { get; init; }
    public required string Value { get; init; }
    public bool Inline { get; init; } = true;
}

/// <summary>通用附属监控面板快照上报请求（<see cref="HealthProtoRoutes.Panel"/>）。</summary>
public sealed record PanelReportRequest
{
    public required string RunId { get; init; }

    /// <summary>同一 Bot 内唯一的面板 ID（与 BotId 组合为 <c>BotId::PanelId</c>）。</summary>
    public required string PanelId { get; init; }

    public required string Title { get; init; }
    public PanelStatusLevel StatusLevel { get; init; } = PanelStatusLevel.Ok;
    public string? Description { get; init; }
    public List<PanelFieldSpec>? Fields { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>通用健康上报应答。</summary>
public sealed record HealthAckResponse
{
    /// <summary>Monitor 是否已接收并处理本次上报。</summary>
    public bool Accepted { get; init; }

    /// <summary>为 <c>true</c> 时表示 <c>RunId</c> 已失效（通常因 Monitor 重启），客户端应立即重注册。</summary>
    public bool NeedReRegister { get; init; }

    public string? Message { get; init; }
}
