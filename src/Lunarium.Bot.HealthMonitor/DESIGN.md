# `Lunarium.Bot.HealthMonitor` & Framework 健康上报体系 — 设计定稿

> 定稿日期：2026-12-24
> 状态：待审阅定稿（代码实施前基线）
> 参考实现：`Lunarium.Bot.Archive`（`LocalHttpServer` RPC、源生成 Proto、`DocumentStore` 状态消息认领）、`Lunarium.Bot.Ticket`（`BotConfig<T>` 标准宿主）、`Lunarium.Bot.Moderation`（`Lunarium.Scheduler` 私有容器接入与 `ComponentBuilderV2` 卡片）
> 说明：本文档替代既有草稿 [`note.md`](./note.md) 作为后续分阶段实施的唯一事实来源。

---

## 1. 目标、架构定位与系统拓扑

### 1.1 核心原则

1. **零预配置主动发现**：`Lunarium.Bot.HealthMonitor` 不在配置中硬编码任何被监控 Bot 列表；所有 Bot 的发现、版本信息、初始调度任务与运行状态均通过注册与上报接口动态建立，并通过持久化注册表跨 Monitor 重启保留。
2. **单机本机环回通信**：全部健康上报流量复用 `Lunarium.Bot.Framework.LocalHttp`（[`LocalHttpServer.cs`](../Lunarium.Bot.Framework/LocalHttp/LocalHttpServer.cs) / [`LocalHttpClient.cs`](../Lunarium.Bot.Framework/LocalHttp/LocalHttpClient.cs)），固定绑定与请求环回地址（`127.0.0.1`），并支持可选 `X-Internal-Token` 鉴权。跨机监控不在一期范围内。
3. **展示与告警解耦**：
   - 展示板专用频道（`DashboardChannelId`）仅做原地编辑，不发送告警消息，保持仪表盘干净可读。
   - 异常与恢复提醒统一推送到独立告警频道（`AlertChannelId`），`Critical` / `Important` 级别按配置 `@PrimaryMaintainerId`（并可选私信）。
4. **一期严格只读诊断**：心跳超时后，Monitor 仅通过 `systemctl --user show` 与 `journalctl --user` 执行只读探查以辅助归因，不做自动重启/停止操作，避免与 systemd 自身的 `Restart=always` 及发布脚本冲突。
5. **上报对业务零侵入、零拖垮**：上报失败、超时或 Monitor 自身宕机时，业务 Bot 仅降级记日志，绝不抛出未捕获异常影响主业务流程。

### 1.2 系统拓扑

```mermaid
flowchart LR
    subgraph Bots["被监控 Bot 进程（Ticket / Archive / Moderation / ...）"]
        HM["HealthMonitor + Reporter"]
        SCH["Lunarium.Scheduler (可选)"]
        SCH -.->|"NextRun / ExecContext"| HM
        HM -->|"LocalHttpClient (127.0.0.1)"| HTTPOut["POST /api/health/*"]
    end

    subgraph Monitor["Lunarium.Bot.HealthMonitor"]
        Srv["LocalHttpServer (127.0.0.1:52000)"]
        Reg["BotRegistry + 状态机"]
        Store[("DocumentStore (注册表与消息 ID)")]
        Eval["HealthEvaluator (10s 巡检对账)"]
        HostM["HostMetrics (1m 采样 + RingBuffer 60)"]
        Probe["SystemdProbe (只读诊断)"]
        Dash["DashboardRenderer"]
        Alert["AlertNotifier (去重 / 恢复)"]
        Cmd["/monitor 运维交互"]
    end

    HTTPOut --> Srv
    Srv --> Reg
    Reg <--> Store
    Eval <--> Reg
    Eval --> Probe
    Eval --> Alert
    Eval --> Dash
    HostM --> Dash
    Cmd --> Reg
    Cmd --> Probe
    Cmd --> Dash

    Dash -->|"原地编辑: 系统 Embed + Bot V2 卡片"| DashCh["DashboardChannelId"]
    Alert -->|"首次异常 / 恢复通知"| AlertCh["AlertChannelId"]
```

### 1.3 项目依赖关系

| 项目 | 依赖变更 | 说明 |
| --- | --- | --- |
| `Lunarium.Bot.Proto` | 无新增依赖 | 零外部/零 Discord 依赖，新增 `Health/` 协议模型、路由常量与源生成 `JsonSerializerContext` |
| `Lunarium.Bot.Framework` | 新增引用 `Lunarium.Bot.Proto` | 当前 `Proto` 无反向引用，不会形成循环依赖；`HealthMonitor` 复用 Proto DTO 与源生成上下文 |
| `Lunarium.Bot.HealthMonitor` | 引用 `Lunarium.Bot.Framework` 与 `Lunarium.Bot.Proto` | 迁移至标准 `BotConfig<GuildConfig>`，移除旧独立健康配置文件与自监控注册 |

### 1.4 Discord Intents 与权限要求

| 项目 | 要求 | 用途 |
| --- | --- | --- |
| Gateway Intents | 最小 `GatewayIntents.Guilds`；若保留 `CommandSynchronizer` 文本命令则需 `GatewayIntents.Guilds \| GatewayIntents.GuildMessages \| GatewayIntents.MessageContent` | 发送/编辑展示板、推送告警、响应 `/monitor` 斜杠命令与组件交互（及可选文本命令 `重新注册`） |
| `ViewChannel` / `ReadMessageHistory` | 必须 | 认领启动前已存在的展示板消息 ID 与发送消息 |
| `SendMessages` | 必须 | 在展示板频道创建/编辑卡片，在告警频道发送提醒 |
| `EmbedLinks` | 必须 | 宿主机系统面板使用 Embed 排版 |

---

## 2. Part 1：通信协议（`src/Lunarium.Bot.Proto/Health/`）

> 现有草稿 [`HealthProto.cs`](../Lunarium.Bot.Proto/Health/HealthProto.cs) 需重构：修正误用的命名空间 `Lunarium.Bot.Framework.Health` → `Lunarium.Bot.Proto.Health`、修正 `StartTimesnap` 拼写笔误、时间统一采用 `DateTimeOffset` / `DateTimeOffset?`，并补齐路由常量与源生成上下文，与 [`ArchiveProtoJsonContext.cs`](../Lunarium.Bot.Proto/Archive/ArchiveProtoJsonContext.cs) 保持一致风格。

### 2.1 路由常量（`HealthProtoRoutes`）

全部接口统一使用 `POST` + `application/json; charset=utf-8`，鉴权头复用 `LocalHttpHeaders.AuthToken`（`X-Internal-Token`）。

| 常量名 | 路由 | 说明 |
| --- | --- | --- |
| `Register` | `/api/health/register` | Bot 启动、重连或收到 `NeedReRegister` 时注册实例并获取 `AllocRunId` 与上报策略 |
| `Heartbeat` | `/api/health/heartbeat` | 高频进程与网关存活心跳（不含业务 Job 细节） |
| `JobStart` | `/api/health/job/start` | 定时/后台任务开始执行上报 |
| `JobFinish` | `/api/health/job/finish` | 任务执行结束上报（成功或失败，含下次预期启动时间） |
| `Incident` | `/api/health/incident` | 非 Job 类运行期故障上报或恢复闭环（支持 `DedupeKey` 合并） |
| `Shutdown` | `/api/health/shutdown` | 进程优雅停机报备，Monitor 转入重启宽限态以避免发版误报 |
| `Panel` | `/api/health/panel` | 通用附属监控面板快照上报（如无 Discord 轻探针 `PgSqlMonitor`），`NeedReRegister` 后自动重发最新快照 |

### 2.2 协议模型（DTO 与枚举）

```csharp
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
public sealed class JobRegistrationSpec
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
public sealed class BotRegisterRequest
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
public sealed class BotRegisterResponse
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
public sealed class HeartbeatRequest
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
public sealed class JobStartRequest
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
public sealed class JobFinishRequest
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
public sealed class IncidentReportRequest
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
public sealed class BotShutdownRequest
{
    public required string RunId { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset SentAt { get; init; }
}

/// <summary>通用健康上报应答。</summary>
public sealed class HealthAckResponse
{
    /// <summary>Monitor 是否已接收并处理本次上报。</summary>
    public bool Accepted { get; init; }

    /// <summary>为 <c>true</c> 时表示 <c>RunId</c> 已失效（通常因 Monitor 重启），客户端应立即重注册。</summary>
    public bool NeedReRegister { get; init; }

    public string? Message { get; init; }
}
```

### 2.3 源生成上下文与约束

- **`HealthProtoJsonContext` & `HealthProtoJson`**：
  - `[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]`
  - 登记上述全部 DTO 与 `List<JobRegistrationSpec>`。
  - 运行时统一通过 `HealthProtoJson.Context` 序列化（显式配置 `Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping` 保留中文原文）。
- **HTTP 状态码约定**：
  - `200 OK`：正常接收；或 `RunId` 不存在时返回 `{ Accepted = false, NeedReRegister = true }`（让客户端直接依据响应体决定重注册，不依赖 401/404 语义混淆）。
  - `400 BadRequest`：JSON 非法、必填字段缺失、数值越界。
  - `401 Unauthorized`：`X-Internal-Token` 校验失败（由 `LocalHttpServer` 自动处理）。
  - `413 RequestEntityTooLarge`：请求体超过 `LocalHttpServerOptions.MaxBodyBytes`（默认 64 KB）。
  - `500 InternalServerError`：服务端内部未捕获异常。
- **字段长度保护上限**（客户端发送前截断，服务端接收时二次兜底截断，防止超长堆栈打爆 JSON 或展示板）：

| 字段 | 上限 |
| --- | --- |
| `BotId` / `BinName` / `JobId` / `Category` / `DedupeKey` | 128 字符 |
| `Version` / `SystemdUnit` / `DisplayName` / `ConnectionState` | 128 字符 |
| `Title` / `StartMessage` / `Reason` | 200 字符 |
| `FormatInfo` | 400 字符 |
| `ErrorMessage` / `Detail` | 1000 字符 |
| `InitialJobs` | 64 条 |

---

## 3. Part 2：`Lunarium.Bot.Framework/Health/` 客户端上报与业务接入

### 3.1 `HealthConfig` 向后兼容扩展

依据 [`project_style.md`](../../project_style.md) §3.3（`UnmappedMemberHandling.Disallow`），既有字段名称**严格保持不变**，仅新增可选属性：

```csharp
public sealed class HealthConfig : IValidatableObject
{
    public const int PortInclusiveMin = 1024;
    public const int PortInclusiveMax = 65535;
    public const string DefaultAuthTokenEnvVar = "HEALTH_MONITOR_RPC_TOKEN";

    // === 既有字段（禁止改名，保证线上 appsettings.json 零破坏）===
    public bool Enabled { get; set; } = false;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 52000;

    // === 新增可选字段 ===
    /// <summary>内部鉴权 Token 密钥文件路径（可选；同机各 Bot 可共用只读 0600 文件）。</summary>
    public string? AuthTokenFile { get; set; }

    /// <summary>密钥文件缺失时回落的环境变量名（缺省回落 <see cref="DefaultAuthTokenEnvVar"/>）。</summary>
    public string? AuthTokenEnvVar { get; set; }

    /// <summary>逻辑 Bot 身份 ID；为空时自动取入口程序集名称（如 <c>Lunarium.Bot.Ticket</c>）。</summary>
    public string? BotId { get; set; }

    /// <summary>systemd unit 名；为空时在 Linux 上尝试从 <c>/proc/self/cgroup</c> 自动提取。</summary>
    public string? SystemdUnit { get; set; }
}
```

- **校验收敛**：`Enabled == true` 时，`Host` 改用 `RpcConfig.IsLoopbackHost(Host)` 校验，强制环回地址（与 `LocalHttpClient` 约束对齐）；`Port` 仍在 `[1024, 65535]`。
- **Token 解析**：`SecretFileReader.ReadSecret(AuthTokenFile, AuthTokenEnvVar ?? DefaultAuthTokenEnvVar, logger, "HealthConfig.AuthTokenFile")`，未配置时传 `null`。
- **存量兼容**：保留 [`HealthMonitorConfig.cs`](../Lunarium.Bot.Framework/Health/HealthMonitorConfig.cs) 与无参 `AddHealthMonitor()` 重载，不破坏尚未迁移的 `DataCenter`。

### 3.2 上报客户端状态机与生命周期

在 [`HealthMonitoring.cs`](../Lunarium.Bot.Framework/Health/HealthMonitoring.cs) 现有本机内存队列（WS 延迟 & 连接事件，兼容 `Notifier.ReConnect`）之外，新增内部协作者 `HealthReporter`（由 `HealthMonitor` 持有并在 `Dispose` / `StopAsync` 时收尾）：

- **`Enabled == false`**：不创建 `LocalHttpClient`，不启动注册/上报后台任务，所有业务调用点为 O(1) 空操作。
- **`Enabled == true`**：
  1. **启动身份采集**：
     - `BinName = Assembly.GetEntryAssembly()?.GetName().Name ?? "UnknownBot"`
     - `BotId = string.IsNullOrWhiteSpace(config.BotId) ? BinName : config.BotId.Trim()`
     - `Version = BuildInfo.Commit`（参见 [`BuildInfo.cs`](../Lunarium.Bot.Framework/BuildInfo.cs)）
     - `StartupId = NanoId.Generate()`
     - `Pid = Environment.ProcessId`
     - `StartedAt = DateTimeOffset.UtcNow`
     - `SystemdUnit = config.SystemdUnit ?? LinuxCgroupProbe.TryGetCurrentSystemdUnit()`
  2. **注册循环**：启动后立即尝试 `POST /api/health/register`（含已声明的 `InitialJobs`）；失败或网络异常则按 `60s` 固定间隔永久重试，直至成功或收到停机取消。若服务端返回 `DuplicateConflict == true`，记录 Critical 日志但不终止进程（交由人工排查）。
  3. **独立心跳循环**：注册成功后，按服务端下发的 `HeartbeatIntervalSeconds`（下限钳制 `>= 5s`）独立循环发送 `POST /api/health/heartbeat`，采集 `_discordClient.ConnectionState`、`_discordClient.Latency`、`Process.WorkingSet64`、`GC.GetTotalMemory(false)` 与线程数。
  4. **失忆自愈（`NeedReRegister`）**：
     - 心跳、Job 或 Incident 收到 `NeedReRegister == true` 时，立即清空当前 `RunId` 并触发一次并发合并（防抖/锁保护）的重注册请求。
     - Job 与 Incident 若因 `NeedReRegister` 失败且重注册成功，自动携带新 `RunId` **重发 1 次**，避免 Monitor 重启瞬间丢失关键执行结果或故障告警。
  5. **优雅停机**：提供 `Task StopAsync(string? reason = null, CancellationToken cancellationToken = default)`（`Dispose` 兜底调用短超时版本），若当前持有有效 `RunId`，发送超时 `1.5s` 的 `POST /api/health/shutdown`；任何异常直接吞掉并记 Debug/Warning。
  6. **绝对容错与非阻塞**：`LocalHttpClient` 单次超时固定 `5s`（停机通知 `1.5s`）；Job/Incident 上报经独立后台任务或有界 `Channel`（满时丢弃最旧并记 Warning，绝不反压业务）；所有网络与序列化异常均在内部捕获记录，绝不向业务调用方抛异常。

### 3.3 业务侧统一接入 API（防碎片化）

为了避免各业务 Bot 散落手写 HTTP 与 `RunId` 拼装，在 `HealthMonitor` 上提供统一入口：

```csharp
/// <summary>单次托管任务的运行期参数。</summary>
public sealed class HealthJobOptions
{
    public string? DisplayName { get; init; }
    public TimeSpan? Timeout { get; init; }
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromMinutes(2);
    public DateTimeOffset? NextExpectedStartAt { get; init; }
    public string? StartMessage { get; init; }
    public bool ImportantOnFailure { get; init; }
}

/// <summary>任务执行体内回填摘要与下次调度时间的上下文。</summary>
public sealed class HealthJobContext
{
    public string JobId { get; }
    public string ExecId { get; }
    public void SetSummary(string formatInfo);
    public void MarkImportant();
    public void SetNextExpectedStart(DateTimeOffset? nextExpectedStartAt);
}
```

- **托管执行封装**（覆盖绝大多数任务场景）：
  - `Task RunJobAsync(string jobId, Func<HealthJobContext, Task> action, HealthJobOptions? options = null, CancellationToken cancellationToken = default)`
  - `Task<T> RunJobAsync<T>(string jobId, Func<HealthJobContext, Task<T>> action, HealthJobOptions? options = null, CancellationToken cancellationToken = default)`
  - 自动流程：生成 `ExecId = NanoId.Generate()` → 异步发 `JobStart` → 计时执行 `action` → 若抛异常则记录 `Success = false`、`ErrorMessage` 并**原样重抛**（绝不吞业务异常）→ `finally` 发 `JobFinish`（带 `DurationMs`、`FormatInfo`、`NextExpectedStartAt`）。
- **`Lunarium.Scheduler 1.3.1` 集成辅助**（参考 [`LUNARIUM_SCHEDULER.md`](../../LUNARIUM_SCHEDULER.md)）：
  - 提供 `RegisterScheduledJobs(LunariumScheduler scheduler)`：启动阶段从 `scheduler.GetJobs()` 收集任务名与 `NextRun` 作为 `InitialJobs`（在注册请求与重注册时自动带上）。
  - 提供轻量执行扩展/包装器：在任务执行期间自动读取 `JobExecutionContext.Current` 获取任务名与快照，并在结束时自动读取 `scheduler.GetJob(name)?.NextRun` 填入 `NextExpectedStartAt`。
- **运行期 Incident 入口**：
  - `void ReportIncident(string category, IncidentSeverity severity, string title, string? detail = null, string? dedupeKey = null)`
  - `void ResolveIncident(string category, string dedupeKey, string title, string? detail = null)`

> 注意：`HealthMonitor` 的 `StartAsync` 建议在宿主 `*BotService.StartAsync` 阶段（`RegisterScheduledJobs` 之后）显式启动上报循环；若未显式调用，首个连接事件或 `Ready` 阶段也可兜底启动。

### 3.4 通用通知发送器、本地回退与反向哨兵（`Lunarium.Bot.Framework/Notifications/`）

1. **统一底层投递与卡片模板**：
   - `IDiscordNotificationSender` / `DiscordNotificationSender`：统一封装 `IMessageChannel` 缓存（404/403 自动淘汰）、`DiscordRetryPolicy` 重试、可选 `RateLimitedExecutor` 限速、未登录保护、精确 `AllowedMentions` 与全异常消化；供 `Framework.Notifier`、`OpsAlertNotifier` 与 `HealthMonitor.AlertNotifier` 共用。
   - `OpsAlertCardBuilder`：统一渲染 `P0`–`P3` 与 `[恢复]` `ComponentBuilderV2` 卡片（可选 `SourceTag` 区分 `[本地回退]` / `[直连]` / `[反向哨兵]`，`HealthMonitor` 服务端卡片省略标签）。
   - `Notifier`：保持既有公开签名，底层改走 `IDiscordNotificationSender`，上线/重连通知统一迁移至 `ComponentBuilderV2`（并修复 `invalidConfig` 打印错变量的遗留 bug、移除未使用的空壳审计方法）。
2. **去重与防风暴保护（`OpsAlertNotifier`）**：
   - 内存级 `DedupeKey` 冷却（默认 `10m`）合并计数（`SuppressedCount`），严重度升级（如 `Error -> Critical`）穿透冷却；
   - 60s 滑动窗口限流保险丝（默认 `5 条/分钟/Bot`）；
   - 恢复闭环（活跃 `DedupeKey` 放行并附带持续时长与合并计数；非活跃键静默跳过，不被冷却/普通限流吞掉）。
3. **回退与直连策略（`HealthConfig.Fallback`）**：
   - 全部字段带安全默认值，存量 `appsettings.json` 零改动即可开箱工作；`ChannelId == 0` 时自动回落到 `DeployerConfig.LogChannelId`。
   - **Monitor 不可用回退**：仅对高优事件（默认 `IncidentSeverity <= Error`，即 P0/P1）及 `Important` Job 失败在未注册/上报失败/重注册重发 1 次仍失败时触发 `[本地回退]`；此前本地回退过的 `DedupeKey` 在 Monitor 恢复后若 `ResolveIncident` 成功送达 Monitor，本地同步补发 `[本地回退]` 恢复卡片关闭悬空告警。
   - **未启用 Monitor 直连模式（`HealthConfig.Enabled == false`）**：`ReportIncident`（满足 `MinSeverity`）与 `RunJobAsync`（`ImportantOnFailure = true` 抛异常时仍原样重抛）自动走 `[直连]` 通道。
   - **反向哨兵**：`HealthConfig.Enabled == true` 且连续不可达超过 `MonitorUnreachableAlertSeconds`（默认 `120s`，`0` 关闭）时，本地发送 1 条 `P1`（不 `@` 人、不私信）`[反向哨兵]` 提醒；重新连通/注册成功后补发 1 条恢复通知。

---

## 4. Part 3：`Lunarium.Bot.HealthMonitor` 服务端核心设计

### 4.1 宿主与目录结构

- **标准宿主迁移**：
  - 迁至 `BotConfig<GuildConfig>` 单文件配置，删除 `appsettings.health.template.json`、`DeployGuildConfig` 及 Monitor 对自身的 `.AddHealthMonitor()` 调用。
  - `Program.cs` 严格保持四段式（日志引导 → 代理 → Host 注册 `HealthMonitorBotService` → 异常兜底 + `RunAsync`）；Bot Token 经 `DeployerConfig.ResolveRequiredBotToken("HEALTHMONITOR_BOT_TOKEN")` 解析。
  - `LogConfigurator.cs` 定义 `RootContext = "HealthMonitorBot"`，`AuditOnlyPrefixes`（如 `["HealthMonitorBot.Audit"]`）与 `SharedAuditPrefixes` 按 [`LUNARIUM_LOGGING.md`](../../LUNARIUM_LOGGING.md) 规范配置。
  - `StopAsync` 顺序：解绑 Discord 事件 → 停 `LunariumScheduler`（`Stop()` + `DisposeAsync()`）→ 停 `LocalHttpServer`（优雅排空）→ `Flush` `DocumentStore` → 停 Discord 客户端 → 释放私有 DI 容器。
- **目录与命名空间规划**（避免 `project_style.md §10` 的 `CS0118` 命名空间与类型同名冲突）：

```text
src/Lunarium.Bot.HealthMonitor/
├── Program.cs
├── LogConfigurator.cs
├── HealthMonitorBot.cs
├── Model/
│   ├── ConfigModel.cs                 # HealthMonitorConfig / GuildConfig / MonitorOptions
│   ├── RegistryModels.cs              # 内存运行时状态 + 持久化文档模型
│   └── HealthMonitorJsonContext.cs    # 源生成 JsonSerializerContext
├── Ingress/
│   └── HealthIngressServer.cs         # 包装 LocalHttpServer，映射 /api/health/* 六个端点
├── Registry/
│   ├── BotRegistryService.cs          # 注册判定、PID 双开检查、RunId 映射、DocumentStore 存取
│   └── HealthEvaluator.cs             # 10s 周期巡检对账、状态跃迁与告警触发
├── HostMetrics/                       # 替代旧 SystemMonitor/（避开同名冲突）
│   ├── ProcModel.cs
│   ├── ProcProbe.cs
│   └── HostMetricsService.cs          # 静态硬件 + 1m 动态采样 + RingBuffer(60)
├── Probing/
│   └── SystemdProbe.cs                # systemctl/journalctl 只读诊断 + /proc 兜底
├── Dashboard/
│   ├── SparklineFormatter.cs          # 8 级 Unicode 竖条与 15m 桶聚合
│   └── DashboardRenderer.cs           # 系统 Embed + 多 Container 分页 Bot 汇总消息 + 专用 PATCH 限流 + 原地编辑/重建
├── Alerting/
│   └── AlertNotifier.cs               # 告警频道发送、@ 维护者、静音与冷却合并
├── SchedulerJob/
│   ├── HostSampleJob.cs               # 每 1 分钟采样宿主机指标
│   ├── HealthEvaluateJob.cs           # 每 10 秒执行全量状态对账
│   └── DashboardRefreshJob.cs         # 每 60 秒刷新展示板
└── AppInteraction/
    ├── MonitorCommands.cs             # /monitor 刷新 / 状态 / 移除 / 静音
    └── MonitorButtonModule.cs         # 宿主机面板「立即刷新」按钮
```

### 4.2 配置模型（`Model/ConfigModel.cs`）

```csharp
public sealed class HealthMonitorConfig : BotConfig<GuildConfig>
{
    public const int DefaultRpcPort = 52000;

    // 继承自 BotConfig<GuildConfig>：
    // - DeployerConfig { DeployerIds, PrimaryMaintainerId, LogChannelId, AllowModifyByInteraction, BotTokenFile, BotTokenEnvVar }
    // - HealthConfig   { Enabled = false }  // Monitor 自身不向自己上报
    // - RpcConfig      { Local = { Enabled = true, Host = "127.0.0.1", Port = 52000, AuthTokenFile, AuthTokenEnvVar }, Remote = {} }
    // - GuildConfigs   { Dictionary<ulong, GuildConfig> }

    public MonitorOptions MonitorOptions { get; set; } = new();
}

public sealed class GuildConfig : IValidatableObject
{
    /// <summary>展示板专用频道 ID（仅原地编辑，不发告警）。</summary>
    [SnowflakeId]
    public ulong DashboardChannelId { get; set; }

    /// <summary>异常与恢复告警频道 ID。</summary>
    [SnowflakeId]
    public ulong AlertChannelId { get; set; }

    /// <summary>高优告警（Critical / Important Job 失败 / 双开冲突）是否 @ 维护者（涵盖 PrimaryMaintainerId、MaintainerIds 与 MaintainerRoleIds）。</summary>
    public bool MentionMaintainerOnCritical { get; set; } = true;

    /// <summary>高优告警中需要 @ 的维护者身份组 ID 列表（可选，允许 null 或空数组，元素不得为 0）。</summary>
    public ulong[]? MaintainerRoleIds { get; set; }

    /// <summary>高优告警中需要 @ 的维护者用户 ID 列表（可选，允许 null 或空数组，元素不得为 0）。</summary>
    public ulong[]? MaintainerIds { get; set; }

    /// <summary>高优告警是否同时尝试私信主维护者。</summary>
    public bool DirectMessageMaintainerOnCritical { get; set; } = false;
}

public sealed class MonitorOptions : IValidatableObject
{
    public int HeartbeatIntervalSeconds { get; set; } = 15;       // 范围 5..300
    public int HeartbeatTimeoutSeconds { get; set; } = 45;        // 必须 >= HeartbeatIntervalSeconds * 2
    public int ShutdownGraceSeconds { get; set; } = 90;           // 优雅停机重启宽限，范围 15..600
    public int EvaluateIntervalSeconds { get; set; } = 10;        // 巡检周期，范围 5..60
    public int SystemSampleIntervalSeconds { get; set; } = 60;    // 系统采样周期，固定支持 60s 驱动 60m 缓冲
    public int DashboardRefreshSeconds { get; set; } = 180;       // 兜底刷新周期，范围 15..300
    public int JobHistoryCapacity { get; set; } = 20;             // 单 Bot Job RingBuffer 容量
    public int IncidentHistoryCapacity { get; set; } = 20;        // 单 Bot Incident RingBuffer 容量
    public int IncidentDedupeMinutes { get; set; } = 10;          // DedupeKey 冷却窗口
    public bool EnableSystemdProbe { get; set; } = true;          // 非 systemd 环境自动降级
    public string DiskMountPath { get; set; } = "/";              // 根分区磁盘采样挂载点
}
```

**`appsettings.template.json` 样例**：

```json
{
  "DeployerConfig": {
    "DeployerIds": [0],
    "PrimaryMaintainerId": 0,
    "LogChannelId": 0,
    "AllowModifyByInteraction": false,
    "BotTokenFile": "/home/xxxx/.secret/Lunarium.Bot.HealthMonitor/HEALTHMONITOR_BOT_TOKEN",
    "BotTokenEnvVar": "HEALTHMONITOR_BOT_TOKEN"
  },
  "HealthConfig": {
    "Enabled": false,
    "Host": "127.0.0.1",
    "Port": 52000
  },
  "RpcConfig": {
    "Local": {
      "Enabled": true,
      "Host": "127.0.0.1",
      "Port": 52000,
      "AuthTokenFile": "/home/xxxx/.secret/Lunarium.Bot.HealthMonitor/HEALTH_MONITOR_RPC_TOKEN",
      "AuthTokenEnvVar": "HEALTH_MONITOR_RPC_TOKEN"
    },
    "Remote": {}
  },
  "MonitorOptions": {
    "HeartbeatIntervalSeconds": 15,
    "HeartbeatTimeoutSeconds": 45,
    "ShutdownGraceSeconds": 90,
    "EvaluateIntervalSeconds": 10,
    "SystemSampleIntervalSeconds": 60,
    "DashboardRefreshSeconds": 180,
    "JobHistoryCapacity": 20,
    "IncidentHistoryCapacity": 20,
    "IncidentDedupeMinutes": 10,
    "EnableSystemdProbe": true,
    "DiskMountPath": "/"
  },
  "GuildConfigs": {
    "0": {
      "DashboardChannelId": 0,
      "AlertChannelId": 0,
      "MentionMaintainerOnCritical": true,
      "MaintainerRoleIds": null,
      "MaintainerIds": null,
      "DirectMessageMaintainerOnCritical": false
    }
  }
}
```

### 4.3 身份判定与双开检测（`POST /api/health/register`）

以 `BotId` 为稳定逻辑身份，以 `StartupId` 区分进程生命周期，结合本机 `/proc/<oldPid>` 存活核验执行 4 分支判定：

| 场景 | 条件 | 动作 | 告警 |
| --- | --- | --- | --- |
| 1. 首次发现 | 注册表中无该 `BotId` | 新建条目、分配 `RunId`、标记待创建卡片、落盘 `FlushAsync` | 不告警（记录日志，可选发上线提示） |
| 2. 同进程续接 | `BotId` 相同且 `StartupId` 相同 | 沿用原记录与卡片、换发新 `RunId`、清除离线态（通常是 Monitor 刚重启或网络重连） | 不计入重启、不发告警 |
| 3. 正常重启 | `BotId` 相同、`StartupId` 不同，且旧实例已发 `/shutdown` 或 `/proc/<oldPid>` 不存在（或 `oldPid == newPid`） | 切换至新 `StartupId` / `RunId`、更新 `Version` 与 `StartedAt`、重启计数 +1 | 若旧态为 `Offline` 则发恢复通知；`Restarting` 宽限内静默恢复 |
| 4. 双开冲突 | `BotId` 相同、`StartupId` 不同、未发 `/shutdown` 且 `oldPid != newPid` 且 `/proc/<oldPid>` 仍存活（核验 `/proc/<oldPid>/cmdline` 或同可执行名以防 PID 复用误判） | 返回 `DuplicateConflict = true` + `Warning`，Bot 状态置为 `DuplicateConflict`，保留原 `RunId` 或拒绝覆盖并显式标红 | 立即发高优告警（含新旧 PID 与启动时间） |

### 4.4 状态机与 10 秒周期巡检对账（`HealthEvaluator`）

遵循 [`project_style.md`](../../project_style.md) §8.2 的周期快照对账思路，避免跨线程事件状态机复杂度。

- **Bot 生命周期状态**：
  - `Online`：心跳正常，无活跃异常 Job / Incident。
  - `Degraded`：心跳正常，但存在漏调度/卡死/失败的 Job，或有未恢复的 `Warning`/`Error`/`Critical` Incident。
  - `Restarting`：收到 `/shutdown`，当前处于 `ShutdownGraceSeconds`（默认 90s）宽限期内。
  - `Offline`：超过 `HeartbeatTimeoutSeconds` 未收到心跳（或 `Restarting` 宽限超时），且 systemd 未判定为正常人工停服。
  - `Stopped`：systemd 返回 `ActiveState == inactive && Result == success`（人工正常停服）或管理员明确移除前标记。
  - `DuplicateConflict`：检测到同 `BotId` 双开冲突。

- **4 类异常判定条件**：

| 异常类型 | 触发条件 | 恢复条件 |
| --- | --- | --- |
| 心跳超时 | `Now - LastHeartbeatAt > HeartbeatTimeout`（且非 `Restarting` 宽限内 / 非 `Stopped`） | 收到有效心跳或同/新实例完成注册 |
| Job 执行卡死 | `IsExecuting && DeadlineAt != null && Now > DeadlineAt + GracePeriod` | 收到同 `ExecId` 的 `JobFinish`（或进程重启） |
| Job 漏调度 | `!IsExecuting && NextExpectedStartAt != null && Now > NextExpectedStartAt + GracePeriod`（且 Bot 在线） | 收到该 `JobId` 的新 `JobStart` / `JobFinish` |
| Job 失败 | `JobFinish.Success == false`（按 `Important` 决定是否升级为高优告警） | 该 `JobId` 下一次 `Success == true` |
| 运行期 Incident | `Resolved == false`；同一 `(BotId, DedupeKey)` 在 `IncidentDedupeMinutes`（默认 10m）冷却窗口内合并计数，不重复发通知 | 收到同 `DedupeKey` 的 `Resolved == true`（或进程重启时标为待确认/自动清理瞬态） |

- **告警去重状态机**：
  - 首次进入异常态 → 发 1 条告警至 `AlertChannelId`（触发时同步执行一次 `SystemdProbe` 只读诊断附在摘要中）。
  - 持续异常期间 → 仅标脏刷新展示板卡片，**不重复刷屏**告警频道。
  - 恢复正常时 → 发 1 条恢复通知至 `AlertChannelId`（注明总持续时长）。
  - 处于 `/monitor 静音` 窗口期内 → 照常更新状态与面板、写入历史缓冲，仅抑制告警消息发送。

### 4.5 持久化设计（`DocumentStore<MonitorRegistryDocument>`）

对齐 [`project_style.md`](../../project_style.md) §7，使用 `Lunarium.Common.Storage.DocumentStore<T>` + 源生成 `HealthMonitorJsonContext`（`List<...>` 代替 `Dictionary<ulong, ...>`，枚举配 `JsonStringEnumConverter<T>`），目录放在 `storage/`（或默认 `DocumentStore/`），设置 `allowCorruptRebuild: true` 并传入 `logError`：

```csharp
public sealed class MonitorRegistryDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<GuildDashboardBinding> GuildDashboards { get; set; } = [];
    public List<BotRegistryEntry> Bots { get; set; } = [];
}

public sealed class GuildDashboardBinding
{
    public ulong GuildId { get; set; }
    public ulong ChannelId { get; set; }
    public ulong SystemMessageId { get; set; }
    public List<ulong> BotListMessageIds { get; set; } = [];
}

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
    public BotHealthStatus LastKnownStatus { get; set; }
    public DateTimeOffset? MutedUntil { get; set; }
    public List<BotCardBinding> CardMessages { get; set; } = [];
    public List<JobRegistrationSpec> KnownJobs { get; set; } = [];
}

public sealed class BotCardBinding
{
    public ulong GuildId { get; set; }
    public ulong ChannelId { get; set; }
    public ulong MessageId { get; set; }
}
```

- **不落盘内容**：高频心跳样本、临时 `RunId` 历史与详细 Job/Incident `RingBuffer` 仅驻留内存，防止频繁写盘。
- **关键写盘时机**：新 Bot 注册、创建/重建面板消息 ID、修改静音时间、手动移除 Bot 时立即调用 `await _store.FlushAsync()`；日常版本/心跳时间更新随防抖落盘。
- **Monitor 重启恢复**：启动加载 `MonitorRegistryDocument` 后原地认领旧面板消息；已在册的 Bot 给予一个重启启动宽限期（如 `max(HeartbeatTimeoutSeconds, 45s)`），期满仍未重新注册/心跳即进入 `Offline` 巡检告警，避免 Monitor 重启期间失联的 Bot 被静默遗忘。

---

## 5. Part 4：宿主机系统监控（`HostMetrics`）与 Systemd 只读诊断（`Probing`）

### 5.1 静态与动态指标采集

- **静态信息**：复用并保留既有 [`ProcProbe.cs`](../Lunarium.Bot.HealthMonitor/SystemMonitor/ProcProbe.cs)（OS、Kernel、.NET 版本、CPU 型号与核数、内存/Swap/根分区总容量）。
- **模型修正**：将 [`ProcModel.cs`](../Lunarium.Bot.HealthMonitor/SystemMonitor/ProcModel.cs) 中 `Loadavg` 的三个字段由 `int` 改为 `double`（Linux `/proc/loadavg` 实际输出如 `0.42 0.35 0.28`）。
- **动态采样**（`HostSampleJob` 每 `60s` 采集一次，写入 `RingBuffer<SystemSample>(capacity: 60)`）：
  - **CPU 使用率**：读取 `/proc/stat` 首行 `cpu user nice system idle iowait irq softirq steal`，与上一次快照做差分计算 `(totalDiff - idleDiff) / totalDiff * 100.0`。首次启动无基准样本时记为 `null`（不伪报 `0%`）。
  - **LoadAvg**：读取 `/proc/loadavg` 前三个浮点数。
  - **内存与 Swap**：单次打开读取 `/proc/meminfo`，同时解析 `MemTotal`、`MemAvailable`、`MemFree`、`Buffers`、`Cached`、`SwapTotal`、`SwapFree`；已用内存按 `MemTotal - MemAvailable` 计算。
  - **磁盘空间**：`DriveInfo` 读取 `MonitorOptions.DiskMountPath`（默认 `/`）的 `TotalSize` / `AvailableFreeSpace`；异常时降级保留 `null` 并记 Warning。

### 5.2 Sparkline 与磁盘进度条渲染规范

- **趋势字符集（`CPU` / `MEM` / `SWAP`）**：8 级 Braille 点阵字符 `⡀⣀⣄⣤⣦⣶⣷⣿`（映射 `0%–100%`）；无样本的历史桶使用中点占位，与数值及 1 小时峰值（CPU）一起渲染于系统面板 inline Field 内（不使用代码块或反引号）。
- **磁盘进度条（`DISK`）**：使用 8 级分数宽 Unicode 方块进度条（`█▉▊▋▌▍▎▏`）展示当前挂载点容量占用，形如 ``DISK `{bar}` {pct} ({used} / {total})``（仅磁盘进度条使用单反引号，面板其余文本均不使用代码块/反引号）。
- **分桶聚合规则**（60 分钟缓冲按 15 分钟窗口划分为 4 个历史桶 + 最新样本桶）：
  - **CPU**：桶内取**平均值**，同时旁注近 1 小时**峰值**（兼顾整体负载趋势与瞬时毛刺可见性）。
  - **MEM / SWAP / DISK**：桶内取**最大值**（防止 OOM / 磁盘打满尖峰被均值抹平）。
- 数据结构预留通用参数，未来如需切换为 12 格（每 5 分钟一格）只需调整参数无需重构缓冲。

### 5.3 `SystemdProbe` 只读诊断

- **Unit 自动发现**：优先使用 `BotRegisterRequest.SystemdUnit`；若缺失，在 Linux 上尝试读取 `/proc/<pid>/cgroup` 提取末段 `*.service`（例如 cgroup v2 路径 `.../app.slice/lunariumbot-ticket.service`）。本地 `ldeploy` 或直接 `dotnet run` 时无 unit，自动返回 `null`。
- **安全护栏（强制）**：
  1. Unit 名必须匹配白名单正则 `^[A-Za-z0-9@._-]+\.service$`，不匹配则拒绝调用子进程并记 Warning。
  2. 严禁拼接 shell 字符串；全部经 `ProcessStartInfo` + `ArgumentList` 直接拉起 `/usr/bin/systemctl` 或 `/usr/bin/journalctl`（或依赖 `PATH` 直接执行对应二进制）。
  3. 单次探查硬超时 `5s`，超时 `Kill(entireProcessTree: true)` 并返回超时说明。
  4. 日志输出截断至末尾 15 行、总字符数 ≤ 1800 字，防止单次详情撑爆 Discord 消息限制。
- **只读命令**：
  - `systemctl --user show <unit> --property=ActiveState,SubState,Result,ExecMainPID,ExecMainStatus,ExecMainCode,NRestarts,ActiveEnterTimestamp,MemoryCurrent --no-pager`
  - `journalctl --user -u <unit> -n 15 --no-pager -o short-iso`
- **4 类根因自动归纳**（仅用于后台心跳失联告警诊断）：

| 判定特征 | 归纳结论 | 告警建议 |
| --- | --- | --- |
| `Result == oom-kill` | 疑似 OOM 被内核强杀 | 高优告警 |
| `ActiveState == activating` 或 `NRestarts` 短时增长 | 崩溃重启循环 | 高优告警 |
| `ActiveState == inactive && Result == success` | 人工正常停服 | 降级为提示，状态转 `Stopped` |
| `ActiveState == active && SubState == running` | 进程存活但心跳中断（疑似假死/死锁） | 高优告警 |
| 无 systemd unit（本地/非托管） | 降级检查 `/proc/<pid>`：区分「进程已退出」与「进程存活但心跳中断」 | 视情况告警 |

> 远端部署契约见 [`deploy.md`](../../deploy.md)：服务均跑在用户级 systemd（`systemctl --user`），不要去掉 `--user`，也不要使用 `sudo`。二期如需在 Discord 卡片提供「重启服务」按钮，须做成默认关闭的配置开关 + `RequireMaintainer` + 二次确认 + Audit 日志。

---

## 6. Part 5：Discord 展示板与运维交互

### 6.1 频道分工与多消息排版

Discord API 禁止在同一条消息内混用 `Embed` 与 `Component V2`，但同一频道内多条消息可以分别采用最适合的排版。**按信息形态分工**（避免每 Bot 一条消息触发频道级 `PATCH` 限流）：

| 展示对象 | 消息形态 | 关键设计 |
| --- | --- | --- |
| 宿主机系统面板（频道首条固定消息） | **`Embed`** + 可选 V1「立即刷新」按钮 | 标题 `🖥️ 宿主机与服务健康监控面板`；5 行描述放 `系统信息`、报告时间（`<t:unix:f> \| <t:unix:R>`）、挂载点与纳管服务数、全局状态汇总以及单反引号 `DISK` 进度条；主体使用 3×3 inline Field：第 1 行 `OS 版本` / `内核版本` / `.Net Runtime`，第 2 行 Braille 趋势图 `CPU` / `MEM` / `SWAP`，第 3 行 `LoadAvg (1/5/15m)` / `系统运行时间` / `最近采样`（无 Embed Footer/Timestamp，除 DISK 进度条外不使用反引号/代码块） |
| 附属监控面板（可选，介于宿主机与 Bot 汇总之间） | **`Embed`**（无按钮） | 由无 Discord 探针等经 `POST /api/health/panel` 推送快照，按 `StatusLevel` 着色，最多 12 个 inline Field；`GuildDashboardBinding.PanelMessages` 持久化消息 ID，Monitor 重启空窗期不误删，所属 Bot 被 `/monitor 移除` 后自动清理 |
| 全部被监控 Bot（每页最多 6 个 Bot，超量自动续页） | **`ComponentBuilderV2` 多 `Container`** | 每个 Bot 占一个独立 `Container`，左侧 `AccentColor` 作健康灯（绿 `Online` / 黄 `Degraded`·`Restarting` / 红 `Offline`·`DuplicateConflict` / 灰 `Stopped`）；固定按 `BotId` 字母序排列，**无内部分隔线、无底部按钮**；单 `TextDisplay` 依次包含标题 + 3 行头部（`Unit \| 版本`、`PID \| 重启`、`运行时长 \| 最后心跳`）、指标行、定时任务摘要与活跃 Incident；单页总文本预算钳制 `≤ 3800` 字符（低于 4000 硬上限）；升级重启首次刷新自动删除旧版独立 Bot 卡片绑定 |

> 规范备注：宿主机系统面板使用 `EmbedBuilder` 是对 [`project_style.md`](../../project_style.md) §6.1「不手拼 `EmbedBuilder`」的**唯一有意识例外**，原因在于 `Component V2` 尚无 inline 多列网格；所有拼装必须严格收敛在 `Dashboard/DashboardRenderer.cs` 内，Bot 汇总页及告警/交互回复一律使用 `ComponentBuilderV2` / `MessagePrefab`。

### 6.2 刷新、限流与自愈策略

- **周期 + 防抖双驱动**：
  - 系统面板与 Bot 汇总页：由 `DashboardRefreshJob` / 周期循环每 `DashboardRefreshSeconds`（默认 `180s`）原地编辑；状态变化触发 `DirtyDebouncer`（`15s` 合并窗口）刷新，全量刷新开头顺带排空脏队列避免背靠背重复编辑。常规 `JobStart` 及摘要未变化的成功 `JobFinish` 不触发标脏。
- **REST 限流与重试**：所有 Discord REST 读/发/改调用统一经 `RateLimitedExecutor` + `DiscordRetryPolicy.HttpRetryPolicyConfig` 执行；其中展示板 `PATCH`（`EditEmbedAsync` / `EditComponentsAsync`）走**专用** `RateLimitedExecutor`（`concurrency: 1, qps: 0.4`，`TokenLimit=1`、间隔 `2.5s`）并传入 `UseSystemClock = false`，彻底低于 Discord 同频道 `5 / 5s` 限流桶且不阻塞 20 QPS 通用告警通道。
- **消息丢失自愈**：编辑已记录的 `MessageId` 时若返回 `404` / Unknown Message，自动在 `DashboardChannelId` 重新发送并调用 `FlushAsync()` 持久化新 `MessageId`。
- **告警通知格式**：`AlertChannelId` 内通过 `OpsAlertCardBuilder` 构建 `ComponentBuilderV2` 结构化容器卡片：`Heading`（标题已含 `BotId` 时正文不重复）→ `Separator` → 多行 `**Key**: value` 正文（`Unit`、`PID`、`分类`、`持续时长`、`冷却期合并次数`及详情）→ `Separator` → 可选 `通知维护者`（涵盖 `PrimaryMaintainerId`、`MaintainerIds` 与 `MaintainerRoleIds`）+ 底部 `-# 时间: <t:unix:R> | <t:unix:d> <t:unix:T>`；仅非恢复高优事件按配置开关执行精准提及或私信。

### 6.3 运维交互（`AppInteraction/`）

全部交互严格遵循 [`project_style.md`](../../project_style.md) §4：
- 鉴权走 `RuleEngine.ValidateAsync` + `BaseRuleSet.RequireMaintainer(deployerIds)`；
- `[Group]` 内的按钮/模态回调**必须**标注 `ignoreGroupNames: true`；
- 按钮回调执行变更/敏感探查前**二次鉴权**；
- 回复一律 `ephemeral: true`；
- 运维变更审计（移除 Bot、设置/取消静音）直接用**根 logger** 打 `HealthMonitorBot.Audit` 上下文，确保落入 `Audit` sink。

| 命令 / 按钮 | 权限 | 行为 |
| --- | --- | --- |
| `/monitor 刷新` | `RequireMaintainer` | 立即触发一轮状态评估并刷新系统面板与全部 Bot 卡片 |
| `/monitor 状态` | `RequireMaintainer` | 返回当前全部已登记 Bot 的紧凑状态列表（含 `BotId`、状态、最后心跳、PID、Unit） |
| `/monitor 移除 <botId>` | `RequireMaintainer` | 从注册表移除已确认下线的 Bot，刷新汇总页并自动清理缩容后的尾页消息 |
| `/monitor 静音 <botId> <分钟数>` | `RequireMaintainer` | 设置告警静音截止时间（`0` 表示立即取消静音），面板标示 `🔇` |
| 宿主机面板按钮「立即刷新」 | `RequireMaintainer` | 立即触发一轮状态评估并刷新系统面板与全部 Bot 汇总页 |
| 卡片按钮「Job 历史」 | `RequireMaintainer` | `ephemeral` 返回该 Bot `RingBuffer` 中最近 20 条 Job 执行记录 |
| 卡片按钮「移除卡片」 | `RequireMaintainer` | 仅 `Offline` / `Stopped` 态启用，行为等价于 `/monitor 移除 <botId>` |

---

## 7. 分阶段实施路线、验证计划与规范约束

### 7.1 实施阶段

| 阶段 | 范围与核心产出 | 验证方式 |
| --- | --- | --- |
| ✅ **Phase 1：协议与客户端基建** | 重构 `src/Lunarium.Bot.Proto/Health/`（`HealthProtoRoutes`、DTO、枚举、`HealthProtoJsonContext`）；`Framework.csproj` 引用 `Proto`；扩展 `HealthConfig`（保持旧键兼容）、实现 `HealthReporter` / `HealthFallbackSink` / `Notifications` / `LinuxCgroupProbe` / `RunJobAsync` / `Lunarium.Scheduler` 集成与 Incident API | `Proto.Tests` 与 `Framework.Tests` 全绿 |
| ✅ **Phase 2：Monitor 宿主与核心引擎** | `HealthMonitor` 迁至 `BotConfig<GuildConfig>`（移除 `appsettings.health.template.json` 与自监控）；实现 `HealthIngressServer`（复用 `LocalHttpServer`）、`BotRegistryService`（4 分支注册 + PID 双开检测 + `DocumentStore`）、`HealthEvaluator`（10s 对账与告警去重状态机） | `HealthMonitor.Tests` 覆盖 4 分支注册、双开冲突、Monitor 重启后 `NeedReRegister` 恢复、卡死/漏调度/宽限/静音状态跃迁 |
| ✅ **Phase 3：宿主机采样与只读诊断** | 重构 `HostMetrics/`（修正 `Loadavg` 为 `double`、实现 `/proc/stat` 差分、`/proc/meminfo`、`DriveInfo` 与 `RingBuffer(60)`）；实现 `Probing/SystemdProbe.cs`（正则白名单、`ArgumentList`、5s 超时、4 类根因归纳、非 systemd 降级） | 单测覆盖差分计算、内存/负载解析、桶聚合、unit 名白名单与 root cause 归纳矩阵 |
| ✅ **Phase 4：展示板、告警与交互** | 实现 `SparklineFormatter`、`DashboardMessageBuilder`（3×3 inline 系统 Embed + Braille 趋势图 + DISK 进度条 + 3 行头部 Bot V2 卡片 + 消息丢失重建 + `DirtyDebouncer` + `RateLimitedExecutor`）、`AlertNotifier`、`/monitor` 与卡片按钮、`SchedulerJob/*` 与 `HealthMonitorBotService` 完整装配 | `HealthMonitor.Tests` 全绿并部署上线（`lunariumbot-healthmonitor`） |
| ✅ **Phase 5：业务 Bot 全量接入与生产部署** | `Archive`、`Ticket`、`Moderation` 全部完成 Job / Incident / 优雅停机与回退适配层接入（`Moderation` 首次直接复用 `LunariumScheduler` 健康接入）并新建 `Ticket.Tests` 与 `ModerationHealthIntegrationTests` | `Archive.Tests`、`Ticket.Tests`、`Moderation.Tests` 全绿；远端 5 个用户级服务（含 `HealthMonitor`）全部在线运行、零报错 |

### 7.2 编码自查清单

1. `src/` 下**禁止**出现 `.ConfigureAwait(false)`。
2. 日志异常**必须**为第一个参数：`_logger.Error(ex, "… {Key}", val)`；审计日志直接走根 logger。
3. 全部 JSON 序列化（HTTP Proto 与 `DocumentStore`）**必须**走源生成 `JsonTypeInfo<T>`，不使用反射重载。
4. `HealthConfig` 既有字段（`Enabled` / `Host` / `Port`）**禁止改名**；不破坏 `DataCenter` 的无参 `AddHealthMonitor()`。
5. 不提交 `appsettings.json`，只更新 `appsettings.template.json`；密钥只经独立文件或环境变量读取。
6. `Program.cs` 保持四段式；业务依赖一律注册在 `HealthMonitorBotService` 私有容器内。
7. 提交按模块拆分，不执行 `git add .` / `git add -u`（避免卷入工作区并行改动）。
