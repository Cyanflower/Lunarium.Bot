# `Lunarium.Bot.Moderation` & `Lunarium.Bot.AI` Agent 扩展 — 设计定稿

> 定稿日期：2026-12-16（架构与配置同步：2026-12-17）
> 规则依据：[论坛防刷屏与反恶意顶帖规则.md](../../Reference/论坛防刷屏与反恶意顶帖规则.md)、[论坛防刷屏规则_数据分析.md](../../Reference/论坛防刷屏规则_数据分析.md)
> 参考实现：`Lunarium.Bot.Archive`（RPC 服务端与持久化规范）、`Lunarium.Bot.Ticket`（审核卡片状态流转与操作记录）、`Lunarium.Bot.AI`（DeepSeek Responses 客户端）

---

## 1. 目标与架构定位

### 1.1 核心原则

1. **职责解耦**：
   - `Lunarium.Bot.Moderation` 为独立 Bot 进程，负责论坛消息监控、规则检测、LLM 预审调查、审计卡片流转、管理指令、提醒/禁言执行、违规账本与对外脱敏公示。
   - `Lunarium.Bot.Archive` 继续独占 `ManageThreads` 权限，作为帖子归档/锁帖生命周期的唯一事实源；`Moderation` 通过本机 HTTP RPC（`127.0.0.1` + `LocalHttpClient` + `Lunarium.Bot.Proto.Archive`）下发优先归档与锁帖指令。
   - **完全独立采集**：不耦合 `foresight_v2` 数据库，直接通过 Discord Gateway 实时采集白名单论坛频道消息，获得真实的 `thread.OwnerId`、`Attachments`、`Stickers`、`MessageSnapshots` 与 `AuditLog`。
2. **人工最终拍板（铁律）**：
   - 规则触发与 LLM 预审**永远不自动执行**任何提醒、禁言、归档、锁帖、记账或公示。
   - 触发后的唯一自动路径是：**入队 LLM 预审 → 按结论发审批卡片 / 审计日志**。一切实质处罚仅在管理员点击审批卡片按钮或执行 `/风控 处罚` 命令后发生。
3. **公示信息保护**：
   - 对外处罚公示卡片（`PublicityChannelId`）**严格脱敏**：不展示任何管理员/操作人信息、不展示内部单号或 AI 调查细节、**不挂具体涉事帖子链接**。
   - 第 1 次违规的「提醒」以系统/版务组名义尝试 DM 发送，不暴露操作管理员；DM 失败时不公开回退，仅在管理卡片上注明 DM 失败。

### 1.2 系统拓扑

```mermaid
flowchart LR
    DG["Discord Gateway (MessageContent + AllUnprivileged)"] --> Det["采集缓存与规则引擎"]
    Det -->|"命中规则 / 幽灵观察到期"| Triage["AI 预审 Agent 队列"]
    Triage <-->|"只读工具 (4个)"| Cache["24h 滑动内存缓存 + 账本"]
    Triage <-->|"Responses API + Tools"| AI["Lunarium.Bot.AI (IAiAgentRunner)"]
    Triage -->|"Dismiss (High/Medium)"| AuditCh["AuditLogChannelId (灰卡 + 捞回按钮)"]
    Triage -->|"Escalate / AI 降级"| ReviewCh["ReviewChannelId (待审卡片)"]
    Triage -->|"全量留痕"| AuditCh
    Staff["管理员点击按钮 / /风控 处罚"] --> Exec["EnforcementExecutor (幂等步骤执行)"]
    Exec -->|"第 1 档 DM / 第 2~6 档 Timeout"| DiscordRest["Discord REST"]
    Exec -->|"OP 优先归档 / 锁帖 (LocalHttpClient)"| Archive["Lunarium.Bot.Archive RPC"]
    Exec -->|"写入 & 7 天清零重算"| Ledger["ViolationLedger"]
    Exec -->|"第 2~6 档脱敏公示"| PubCh["PublicityChannelId"]
```

### 1.3 Discord 意图与权限要求

| 项目 | 要求 | 用途 |
|---|---|---|
| Gateway Intents | `GatewayIntents.AllUnprivileged \| GatewayIntents.MessageContent` | 读取论坛帖消息正文、附件、贴纸、回复与删除事件（不需要 `GuildMembers`） |
| `ViewChannel` / `ReadMessageHistory` | 必须 | 读取白名单论坛帖子及元信息 |
| `SendMessages` / `SendMessagesInThreads` | 必须 | 发审批卡、审计日志卡、脱敏公示卡 |
| `ModerateMembers` | 必须 | 执行 / 撤销 Discord 禁言（Timeout） |
| `ViewAuditLog` | 强烈推荐 | 区分短时删除消息是「OP 自删」还是「管理员删消息」；缺省时自动降级并在卡片标注 |

---

## 2. Part 1：`Lunarium.Bot.AI` 多轮 Tool-Calling Agent 扩展

### 2.1 设计原则

- **零破坏兼容**：现有 [IAiClient.cs](../Lunarium.Bot.AI/Abstractions/IAiClient.cs) 保持「无状态、单次、非流式」定位不变，`Lunarium.Bot.Ticket` 等调用方无需任何修改。
- **独立 Agent 抽象**：在 `Lunarium.Bot.AI` 新增同级接口 `IAiAgentRunner`，底层复用 `DeepSeekResponsesClient` 的 HTTP 客户端、Key 提供器、重试策略、错误映射与 `AiSchema` 导出器。
- **严格适配 DeepSeek `/responses` 协议**（以 [create-response.md](../../Reference/deepseek-api-ref/ref/api/create-response.md) 与 [thinking_mode.md](../../Reference/deepseek-api-ref/ref/guides/thinking_mode.md) 为准）：
  - Responses API 无状态，每轮由客户端回传完整 `input` 历史项；
  - **关键协议约束**：请求携带 `tools` 且开启思考模式（`Effort != None`）时，每轮响应返回的 `reasoning` output item **必须原样回传**到下一轮 `input` 中，否则服务端返回 `400`；
  - 保持 `instructions` 与 `tools` 定义每轮恒定，充分利用 DeepSeek 自动 Prefix KV Cache。

### 2.2 新增公开抽象（`src/Lunarium.Bot.AI/Agent/`）

```csharp
namespace Lunarium.Bot.AI;

/// <summary>供 Agent 调用的单个函数工具定义。</summary>
public sealed class AiToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required JsonNode ParametersSchema { get; init; }
    public required Func<JsonElement, CancellationToken, Task<string>> ExecuteAsync { get; init; }

    /// <summary>强类型构造：自动用 AiSchema.Export 导出参数 Schema 并反序列化参数。</summary>
    public static AiToolDefinition Create<TArgs>(
        string name,
        string description,
        JsonTypeInfo<TArgs> argsTypeInfo,
        Func<TArgs, CancellationToken, Task<string>> handler);
}

/// <summary>多轮 Tool-Calling Agent 请求。</summary>
public sealed record AiAgentRequest
{
    /// <summary>恒定系统指令（放规则全文与调查要求，命中前缀缓存）。</summary>
    public required string Instructions { get; init; }

    /// <summary>本次任务的动态输入（触发摘要、嫌疑人 ID 等）。</summary>
    public required string Input { get; init; }

    /// <summary>允许模型调用的工具集合（名称唯一，符合 ^[a-zA-Z0-9_-]{1,128}$）。</summary>
    public required IReadOnlyList<AiToolDefinition> Tools { get; init; }

    public string? Model { get; init; }
    public AiReasoningEffort Effort { get; init; } = AiReasoningEffort.Low;
    public int MaxTurns { get; init; } = 6;
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public int MaxToolOutputChars { get; init; } = 12_000;
    public int? MaxOutputTokens { get; init; } = 2048;
    public double? Temperature { get; init; }
}

/// <summary>单次工具调用轨迹（供审计与排障）。</summary>
public sealed record AiAgentToolTrace(
    int Turn,
    string ToolName,
    string CallId,
    string ArgumentsSummary,
    bool Succeeded,
    int OutputLength,
    TimeSpan Duration);

/// <summary>Agent 运行完成后的结构化结果。</summary>
public sealed record AiAgentResult<T>
{
    public required T Output { get; init; }
    public required string RawText { get; init; }
    public required AiUsage TotalUsage { get; init; }
    public required int TurnsUsed { get; init; }
    public required IReadOnlyList<AiAgentToolTrace> Traces { get; init; }
    public required string Model { get; init; }
    public required TimeSpan Duration { get; init; }
    public bool ForcedFinalTurn { get; init; }
}

/// <summary>支持多轮工具调用并以结构化 JSON 收口的 AI Agent 运行器。</summary>
public interface IAiAgentRunner
{
    bool IsAvailable { get; }

    Task<AiAgentResult<T>> RunAsync<T>(
        AiAgentRequest request,
        JsonTypeInfo<T> outputTypeInfo,
        CancellationToken cancellationToken = default);
}
```

### 2.3 `ResponsesWireModels` 与循环执行逻辑

1. **Wire 层扩展（`DeepSeek/ResponsesWireModels.cs` & `AiJsonContext.cs`）**：
   - `ResponsesRequest` 新增可选字段：`Tools`（`List<ResponsesTool>?`）、`ToolChoice`（`object?`，写 `"auto"` / `"none"`），`Input` 改为 `List<ResponsesInputItem>`。
   - `ResponsesInputItem` 统一承载 4 种 `type`（配合 `JsonIgnoreCondition.WhenWritingNull`）：
     - `message`：`Role` + `Content`（`input_text` / `output_text`）
     - `reasoning`：`Content`（`reasoning_text`）
     - `function_call`：`CallId` + `Name` + `Arguments`
     - `function_call_output`：`CallId` + `Output`
   - `OutputItem` 补充 `Id`、`CallId`、`Name`、`Arguments`，解析 `message` / `reasoning` / `function_call`。
   - 抽出内部传输类 `DeepSeekResponsesTransport`（负责 Key 读取、HTTP 发送、429/5xx 指数退避重试、单次超时），供 `DeepSeekResponsesClient` 与 `DeepSeekAgentRunner` 共用。

2. **多轮循环与护栏（`DeepSeekAgentRunner`）**：
   - 总超时由 `CancellationTokenSource.CreateLinkedTokenSource(ct)` + `CancelAfter(request.TotalTimeout)` 统一兜底。
   - 每轮请求携带固定 `Instructions`、`Tools`、`Text = json_schema(outputTypeInfo)` 与 `ToolChoice = "auto"`。
   - 收到响应后：
     - 累加本轮 `AiUsage`（`InputTokens`、`CachedInputTokens`、`OutputTokens`、`ReasoningTokens`）。
     - 若 `Output` 包含 `function_call`：
       1. 将本轮响应中的 `reasoning` items、`message` items（若有）、`function_call` items 按原顺序追加回 `input`。
       2. 逐个执行工具：未知工具名、参数 JSON 非法、或工具抛异常时，捕获并构造 `{"error": "..."}` 作为 `function_call_output` 回喂模型，不炸整个流程；返回文本超过 `MaxToolOutputChars` 时截断并附加 `"...[已截断]"`。
       3. 把所有 `function_call_output` items 追加进 `input`，进入下一轮。
     - 若 `Output` 不含 `function_call`：提取 `output_text` 并按 `outputTypeInfo` 反序列化返回 `AiAgentResult<T>`。
   - **强制收口**：若跑满 `MaxTurns` 时最后一轮仍输出了 `function_call`，先执行工具回填 `function_call_output`，再额外追加一轮 `ToolChoice = "none"`（仍保留 `Tools` 数组以维持 KV Cache 前缀与思考模式兼容），强制产出最终结构化 JSON。
   - **DI 注册**：`AddLunariumAi(...)` 内自动追加 `services.TryAddSingleton<IAiAgentRunner, DeepSeekAgentRunner>()`。

---

## 3. Part 2：`Lunarium.Bot.Moderation` 核心设计

### 3.1 配置模型（`Model/ConfigModel.cs`）

遵循 `ConfigLoader<ModerationConfig>` + `BotConfig<GuildConfig>`（来自 `Lunarium.Bot.Framework`）+ `AiConfig`（来自 `Lunarium.Bot.AI`）+ `UnmappedMemberHandling.Disallow`；健康上报配置已合并进主配置的 `HealthConfig` 节（不再使用独立 `appsettings.health.json`）。**所有密钥不写入配置文件**：
- Bot Token（必填）：按 `DeployerConfig.BotTokenFile`（绝对路径密钥文件，优先；缺失时自动回落）> `DeployerConfig.BotTokenEnvVar` / `MODERATION_BOT_TOKEN` 环境变量解析
- AI API Key（可选，缺省自动降级直推人工）：按 `运行期内存（/llm配置 设置密钥）> AiConfig.ApiKeyFile（支持 /llm配置 重载密钥 / 覆盖密钥）> AiConfig.ApiKeyEnvironmentVariable（默认 DEEPSEEK_API_KEY）` 解析
- Archive RPC Token（可选）：按 `RpcConfig.Remote.Archive.AuthTokenFile > AuthTokenEnvVar / ARCHIVE_RPC_TOKEN` 解析

```csharp
public sealed class ModerationConfig : BotConfig<GuildConfig>
{
    public const string ArchiveRpcServiceName = "Archive";

    // 继承自 BotConfig<GuildConfig>：
    // - DeployerConfig { DeployerIds, PrimaryMaintainerId, LogChannelId, AllowModifyByInteraction, BotTokenFile, BotTokenEnvVar, GetMaintainerIds(), ResolveRequiredBotToken() }
    // - HealthConfig   { Enabled = false, Host = "127.0.0.1", Port = 52000 }
    // - RpcConfig      { Local = null, Remote["Archive"] = { Scheme = "http", Host = "127.0.0.1", Port = 52002, TimeoutSeconds = 30, AuthTokenFile, AuthTokenEnvVar } }
    // - GuildConfigs   { Dictionary<ulong, GuildConfig> }

    /// <summary>LLM 预审配置（支持免重启热更新）。</summary>
    public AiConfig AiConfig { get; set; } = new();
}

// 来自 Lunarium.Bot.AI（0 依赖 Framework / Discord.Net）：
// AiConfig { Enabled = true, BaseUrl = "https://api.deepseek.com", DefaultModel = "deepseek-flash",
//            ReasoningEffort = "Low", ApiKeyFile = null, ApiKeyEnvironmentVariable = "DEEPSEEK_API_KEY",
//            RequestTimeoutSeconds = 90, MaxRetries = 2 }

public sealed class GuildConfig : IValidatableObject
{
    /// <summary>运行模式（Active 正常 / ObserveOnly 仅观察不出手 / ReadOnly 只读不触发新卡片，支持 /维护 编辑配置 热切换）。</summary>
    public ModerationMode Mode { get; set; } = ModerationMode.Active;

    /// <summary>前 3 次温和提醒档（第 1~3 档）且 AI High 置信度 Escalate、非疑似脚本/反规避时自动提醒并记账（支持热切换，默认关闭）。</summary>
    public bool AutoNotify { get; set; }

    /// <summary>需要监控的论坛频道 ID 白名单（仅监控这些论坛下的帖子）。</summary>
    public List<ulong> MonitorForumChannelIds { get; set; } = [];

    /// <summary>管理身份组 ID（可执行审单按钮与 /风控 命令，且自动豁免消息检测）。</summary>
    public List<ulong> StaffRoleIds { get; set; } = [];

    /// <summary>额外豁免检测的身份组 ID（例如官方协管/活动账号）。</summary>
    public List<ulong> ExemptRoleIds { get; set; } = [];

    /// <summary>管理待审卡片频道（只收需要管理员点按钮处理的卡片）。</summary>
    [SnowflakeId]
    public ulong ReviewChannelId { get; set; }

    /// <summary>
    /// 全量风控审计日志频道（无论 AI 放行或上报均记录；可与 ReviewChannelId 相同，0 表示不单独输出日志流）。
    /// </summary>
    public ulong AuditLogChannelId { get; set; }

    /// <summary>对外脱敏处罚公示频道（第 4 档及以上推送；0 表示不发送公示）。</summary>
    public ulong PublicityChannelId { get; set; }

    /// <summary>异议申诉 / 联系管理频道（0 表示不附带频道跳转链接）。</summary>
    public ulong AppealChannelId { get; set; }

    /// <summary>/风控 斜杠命令允许使用的管理频道（0 表示不限频道）。</summary>
    public ulong StaffCommandChannelId { get; set; }

    /// <summary>规则参数（均有默认值，对齐《帖区顶帖与捞帖规范（试行版）》）。</summary>
    public RuleThresholds Thresholds { get; set; } = new();
}

public sealed class RuleThresholds : IValidatableObject
{
    public int MinSubstantiveChars { get; set; } = 5;
    public int BurstMergeMinutes { get; set; } = 2;
    public int OpOtherReplyExemptMinutes { get; set; } = 10;
    public int CleanResetDays { get; set; } = 7;

    public int NonOpSingleThreadMaxPerHour { get; set; } = 2;
    public int NonOpSingleThreadMaxPerDay { get; set; } = 12;
    public int CrossThreadWindowMinutes { get; set; } = 10;
    public int CrossThreadMinThreads { get; set; } = 16;

    public int NewThreadMaxAgeDays { get; set; } = 30;
    public int NewThreadMaxPerHour { get; set; } = 2;
    public int NewThreadMaxPerDay { get; set; } = 12;

    public int OldThreadImmediateCooldownMinutes { get; set; } = 60;
    public int OldThreadSoftCooldownMinutes { get; set; } = 110;
    public int OldThreadSoftViolationMinCount { get; set; } = 2;

    public int OldMultiRhythmAWindowMinutes { get; set; } = 110;
    public int OldMultiRhythmAMaxBumps { get; set; } = 5;
    public int OldMultiRhythmBWindowMinutes { get; set; } = 345;
    public int OldMultiRhythmBMaxBumps { get; set; } = 15;
}
```

---

### 3.2 文本归一化、低信息量判定与 24h 滑动缓存

#### 3.2.1 实质内容与低信息量判定（`Detection/MessageAnalyzer.cs`）

对白名单论坛帖内的每条非 Bot、非豁免用户消息，计算 `AnalyzedMessage`：

1. **实质附件 / 转发优先放行**：
   - 若存在任意附件的 `ContentType` 不以 `image/gif` 开头（且文件名不以 `.gif` 结尾），**或** `MessageSnapshots.Count > 0`（Discord 转发消息），直接标记 `HasSubstantiveMedia = true` → **非低信息量**，且 `StrictKey = null`（不计入同贴重复刷屏）。
2. **纯 GIF 识别**：
   - 仅含 `.gif` 附件，或正文除去空白后仅剩 `tenor.com` / `giphy.com` / `klipy.com/gifs` / `*.gif` 链接（以及对应 Embed），视为纯 GIF（有效字数 = 0）。
3. **可见有效字数 `VisibleCharCount`**：
   - 依次剔除：Discord 自定义表情 `<a?:[A-Za-z0-9_]+:[0-9]+>` → 纯 GIF 链接 → Unicode Emoji（按 `Rune` / 文本元素覆盖表情区段、变体选择符 `U+FE0F` 与 ZWJ `U+200D` 序列）→ 所有标点符号（`CharUnicodeInfo` Punctuation / Symbol）与空白字符。
   - 剩余文本长度（按 `Rune` 数）为 `VisibleCharCount`；满足 `!HasSubstantiveMedia && VisibleCharCount < MinSubstantiveChars(5)` 时为单条低信息量。
4. **`StrictKey`（精确重复键）**：
   - 若 `HasSubstantiveMedia == true`，`StrictKey = null`。
   - 否则对原始 `Content` 做：Unicode NFKC → 小写 → `<a?:name:id>` 替换为 `:name:` → 折叠连续空白并 `Trim`。
   - 若结果为空且 `StickerIds.Count > 0`，取 `sticker:` + 排序后贴纸 ID 拼接；若仍为空且存在纯 GIF URL，取归一化 URL；仍为空则 `StrictKey = null`。
   - 直接保存归一化文本（截断上限 256 字符）用于严格相等比对，零哈希碰撞。
5. **Reply 豁免**：
   - `IsReplyToOther = ReferencedMessageId is not null && ReferencedAuthorId is not null && ReferencedAuthorId != AuthorId`（自己回复自己**不豁免**）。

#### 3.2.2 24 小时滑动缓存（`Detection/ForumMessageCache.cs`）

- 内存按 `GuildId` 维护双索引：
  - `ThreadTimeline`（`Dictionary<ulong, ThreadWindow>`）：每帖最近 24h 消息有序列表（含已删消息原文快照、`DeletedAt`、`LifeSeconds`、`DeleteActorKind`）及 `ThreadMeta`（`ForumChannelId`、`CategoryId`、`ForumName`、`Title`、`OwnerId`、`CreatedAt`）。
  - `UserTimeline`（`Dictionary<ulong, List<CachedForumMessage>>`）：每用户最近 24h 跨帖发言记录。
- `OwnerId` 获取：优先取 `SocketThreadChannel.OwnerId`；若为 0 则走 `RateLimitedExecutor` + `DiscordRetryPolicy` 调一次 REST 补齐并缓存到 `ThreadMeta`。
- 维护与落盘：
  - 通过 `Lunarium.Common.Debounce.DirtyDebouncer`（3 分钟防抖）在缓存标脏时自动将近 24h 窗口流式原子写入 `DocumentStore/ModerationMessageWindow.json`（避免 5 MB 级滑窗文档经 `DocumentStore` JSON 往返深拷贝产生 LOH 抖动与双份内存驻留），并在优雅停机时强制 `FlushAsync`，保证 Bot 重启不丢失 24h 频率/冷却计数、删消息记录以及 AI 可查上下文；
  - 已删除消息**继续保留**在 24h 滑窗内参与频率/冷却/刷楼与脚本统计（取消旧版“幽灵顶帖”独立规则，避免误伤整理版面删旧顶帖的作者）；
  - 后台周期任务托管于私有容器的 `Lunarium.Scheduler`：`CacheMaintenanceJob`（每 10 分钟清理超过 24h 外加 1h 冗余的历史记录）与 `ModerationCaseArchiveJob`（每 30 分钟归档超过 7 天的终态单据）。

---

### 3.3 六条检测规则、独立脚本侦测与防抖合并（`Detection/RuleDetectionEngine.cs` & `Detection/ScriptPatternDetector.cs`）

| 规则枚举 | 适用身份 | 触发条件 | 关键边界处理 |
|---|---|---|---|
| `NonOpSingleThreadFreq` | 非 OP | 同帖（不区分新老帖）1h 内纯顶帖 **> 2 次**，或 24h 内 **> 12 次**（已删消息仍计入） | 与 OP 新帖对齐：按 2m burst 合并计次，紧邻他人发言 ≤ 10m 及 Reply 他人豁免 |
| `NonOpCrossThreadSweep` | 非 OP | 10 分钟内，在 **≥ 16 个不同帖子**发送低信息量消息（非 Reply 他人） | 同贴连发只记 1 个帖子；触发时收集窗口内全部涉事帖与消息 |
| `OpNewThreadFreq` | OP（≤ 30d 新帖） | 保护期单帖底线：同新帖 1h 内纯自顶 **> 2 次**，或 24h 内 **> 12 次** | 帖龄优先取 `CreatedAt`，缺失时由 Discord Snowflake 离线反推；新帖**不进入**老帖多作品 A/B 统计 |
| `OpOldThreadCooldown` | OP（> 30d 老帖） | 同老帖纯自顶相邻间隔 **< 60m** 单次立即触发；**60~110m** 轻度踩线在 24h 内累计 **≥ 2 次**触发 | ≥ 110m（2h 减 10m 容差）放行；同 2m burst 内拆分发言不重复触发冷却 |
| `OpOldMultiThreadRhythm` | OP（> 30d 老帖） | 同一大分区（Category）内 24h 涉及 ≥ 2 篇老帖时，采用**双滑窗预算模型**：A（110m 内 ≤ 5 次）与 B（345m 内 ≤ 15 次）均不满足且当前消息落在超标窗口内触发 | 无需显式分批 `BatchGap`，避免“散装 1+1”误杀与串联绕过；不同大分区独立统计 |
| `ScriptPatternSuspected` | 全员 | ① 单帖 2m burst 去重后连续子段 ≥ 5 次高度等距（跨度 ≥ 15m，最小间隔 ≥ 60s，极差 ≤ `min(max(5s, avg*1%), 15s)`）；② 已确认自删（`Self`）的 ≤ 10s 短删 ≥ 5 次且 ≥ 80% 集中于 `[中位数±1s]`；③ 固定顺序 2~4 帖多轮循环且轮次间隔规律 | 仅 ≤ 10s 低信息量短删补查 Audit Log 区分 `Self`/`Moderator`/`Unknown`；命中本规则强制转人工审单，永不自动提醒 |

> 历史枚举 `NonOpSameThreadRepeat`、`OpHighFreqSelfBump`、`OpGhostBump` 仅保留用于反序列化旧单据与账本，不再由规则引擎产出。

**8 档阶梯处罚与 `AutoNotify` 自动提醒**：
- 第 1~3 档：OP 与非 OP 均为温和 DM 提醒 + 记账，**不附加帖子归档/锁帖、不进入处罚公示**；
- 第 4~8 档：禁言 `1h / 6h / 12h / 18h / 24h` + OP 涉事帖 `优先归档 12h / 24h / 48h`、`归档并锁帖 24h / 72h` + 进入脱敏处罚公示区（第 8 档附人工复核提示）。
- 当 `GuildConfig.AutoNotify=true`、服务器处于 `Active` 模式、AI 预审为 `Escalate + High` 且非降级/非反规避、未命中 `ScriptPatternSuspected`、且用户当前推荐档位为 **1~3 档**时，系统自动发送温和提醒并记账；第 4 档起或疑似脚本/反规避一律转人工审单。
- **防竞态调度与合并窗口**：`_inFlightUsers` 与 `_deferredQueues` 由短临界区锁统一保护并配合 `BoundedChannelFullMode.Wait`，确保在途触发零丢失；已处理单据的 10 分钟同事件合并窗口锚定首次结案/创建时间 `ClosedAt`（不再被 `LastUpdatedAt` 无限续期），且新脚本触发或已执行 OP 单据带入新涉事帖时独立开单。

**防抖与去重（防止扫楼/连刷轰炸 LLM 与管理频道）**：
1. 若同 `(GuildId, UserId)` **已存在 `PendingReview` 状态的 `ModerationCase`**：
   - 不再重复调用 LLM、不新开单据；
   - 直接把新增命中的规则、新增涉事帖子 ID 和新证据消息合并写入该单据，并做 5 秒防抖后原地刷新审批卡片。
2. 若同 `(GuildId, UserId)` **正在 `AiTriaging` 队列中**：新事件并入该用户的待审快照，避免并发跑多份 Agent。
3. 若同 `(GuildId, UserId)` 刚被 AI 判 `Dismiss`：对同一规则设 10 分钟静默冷却（若触发了**不同规则**或新增计数翻倍则打破冷却重新预审）。

---

### 3.4 LLM 预审 Agent 流水线（`Triage/ModerationTriageService.cs`）

- **异步解耦队列**：通过有界 `Channel<TriageJob>` + 最大并发 3 的后台 Worker 执行，绝不阻塞 Discord Gateway 线程。
- **4 个纯缓存只读工具**（全部读取 `ForumMessageCache` 与 `ViolationLedgerService`，零 Discord REST 调用）：
  1. `get_thread_context(thread_id, around_message_id?, limit?)`：返回该帖缓存内前后文（默认最多 30 条），含时间差、作者角色标签（`[OP]` / `[嫌疑人]` / `[他人]`）、Reply 指向、附件/贴纸摘要、已删标记与存活秒数。
  2. `get_user_recent_messages(user_id, window_hours?, thread_id?)`：返回嫌疑人近 24h 在监控论坛内全部消息与删除记录（最多 50 条），直观呈现跨帖扫楼或多帖自顶模式。
  3. `get_thread_meta(thread_id)`：返回所属论坛分区名、帖子标题、OP ID、发帖时间。
  4. `get_user_violation_history(user_id)`：返回当前有效违规次数、7 天清零倒计时、历史处罚与撤销记录。
- **结构化输出 `TriageVerdict`**（源生成 `JsonTypeInfo<TriageVerdict>`）：
  ```csharp
  public enum TriageDecision { Escalate, Dismiss }
  public enum TriageConfidence { High, Medium, Low }

  public sealed record TriageVerdict
  {
      public required TriageDecision Decision { get; init; }
      public required TriageConfidence Confidence { get; init; }
      /// <summary>给管理员看的简明现场结论（≤ 300 字）。</summary>
      public required string Summary { get; init; }
      /// <summary>是否观察到反规避特征（卡字数、凑废话、发后秒删等）。</summary>
      public bool AntiEvasionSuspected { get; init; }
      /// <summary>反规避补充说明（无则为 null）。</summary>
      public string? AntiEvasionNote { get; init; }
      /// <summary>AI 圈定的涉事帖子 ID 列表（仅允许来自缓存真实数据，服务端二次校验）。</summary>
      public List<ulong> InvolvedThreadIds { get; init; } = [];
      /// <summary>AI 圈定的核心证据消息 ID 列表（服务端二次校验）。</summary>
      public List<ulong> KeyEvidenceMessageIds { get; init; } = [];
  }
  ```
- **安全护栏与降级**：
  - `AiConfig.Enabled == false`、API Key 缺失、超时或任何 `AiException`：自动降级为 `Escalate`，标记 `AiFallback = true` 并说明原因，照常推管理审批卡片。
  - 若 AI 返回 `Dismiss` 但 `Confidence == Low`：策略自动强制升格为 `Escalate`（宁可多让管理看一眼，不漏判模糊样本）。
  - AI 输出的 `InvolvedThreadIds` 与 `KeyEvidenceMessageIds` 均与规则触发集合做交集/白名单校验，防止模型幻觉编造不存在的 ID。

---

### 3.5 单据模型、卡片状态流转与操作日志（参考 `Lunarium.Bot.Ticket`）

#### 3.5.1 持久化单据 `ModerationCase`（每单据独立 JSON 文件）

单号格式 `Mod-00001`（全局递增，参考 `Ticket-00001`）。

存储布局（参考 `TicketLocalData`）：

```text
storage/ModerationCases/
├── CaseId.json                 # KeyValueStore 发号器（启动时与磁盘最大编号对账）
├── cases/mod-00001.json        # 活跃单据（启动加载到内存）
└── archive/mod-00001.json      # 归档单据（按需读取）
```

- 每张单据独立文件，更新只原子重写该单据（`.tmp` + `File.Move`），不重写全量单据；
- 单个文件损坏只跳过该单据，不阻断其余单据加载；
- 活跃单据常驻内存；终态单据（`Executed` / `DismissedByAi` / `DismissedByStaff` / `Revoked`）超过 7 天后由 `ModerationCaseArchiveJob` 移入归档目录（每 30 分钟扫描一次）；
- 归档单据仍可按 CaseId 按需读取，必要时可原子更新；归档 AI 放行单据被捞回转 `PendingReview` 时会移回活跃目录；
- 离线分析/评测使用的 `ModerationCases.json`（`ModerationCaseDocument`）仅是快照格式，不参与运行时读写。

```csharp
public enum ModerationCaseStatus
{
    DismissedByAi,    // 灰色：AI 放行（仅在 AuditLogChannelId，带「人工捞回转审」按钮）
    PendingReview,    // 蓝色：等待管理员审批（在 ReviewChannelId，带执行/自定义/忽略/证据按钮）
    Executing,        // 过渡态（内存锁 + 落盘，防止双人并发重复点）
    Executed,         // 绿色：全部步骤执行成功（终态，保留操作记录与「查看完整证据」）
    PartialFailed,    // 橙色：部分步骤失败（带「重试失败步骤」与「标记人工接管」按钮）
    DismissedByStaff, // 深灰：管理员判误报忽略（终态）
    Revoked,          // 暗黄：已通过 /风控 撤销 回滚（终态）
}
```

关键持久化字段：
- 基本信息：`CaseId`、`GuildId`、`TargetUserId`、`TargetDisplayName`、`IsOpViolation`、`Source`（`AutoDetected` / `ManualCommand`）、`CreatedAt`、`LastUpdatedAt`
- 规则与证据：`TriggeredRules`、`InvolvedThreadIds`、`EvidenceSnapshots`（保留消息原文/时间/存活秒数/附件摘要，删除消息后仍可查证）
- AI 预审快照：`TriageResult`（含 `Verdict`、`AiFallback`、`FallbackReason`、`ToolTraceSummary`、`TokenUsageSummary`）
- 频道与消息定位快照（防后续改配置找不回旧卡片）：
  - `ReviewChannelId` / `ReviewMessageId`
  - `AuditLogChannelId` / `AuditLogMessageId`
  - `PublicityChannelId` / `PublicityMessageId` / `AppealChannelId`
- 执行计划与断点状态 `CaseExecutionState`：
  - `AppliedTier`（1~6）、`EffectiveReason`、`CustomTimeoutOverride`、`CustomThreadActionOverride`（`None / PriorityArchive / ThreadLock`）、`CustomThreadDurationOverride`
  - `UserActionStep`（状态 + DM 失败警告标志 + 禁言到期时间）
  - `ThreadSteps`（每涉事帖独立跟踪：`ThreadId`、`Action`、`SequenceId = $"mod-{caseId}-t-{threadId}"`、`Status`、`Detail`）
  - `LedgerRecordId`（已写入账本的记录 ID，防重试重复记账）
  - `PublicitySent`
- 完整操作记录 `List<CaseOperationLog>`：每次状态流转、证据合并、按钮审批、失败重试、人工捞回、撤销均追加 `(Timestamp, ActorId, Action, Detail)`，在卡片上渲染操作日志区块。

#### 3.5.2 状态流转图

```mermaid
stateDiagram-v2
    [*] --> DismissedByAi : "AI 判放行 (High/Medium)"
    [*] --> PendingReview : "AI 判上报 / Low 置信度 / AI 降级"
    [*] --> Executing : "/风控 处罚 手动建单"

    DismissedByAi --> PendingReview : "管理点 [人工捞回转审]"
    PendingReview --> PendingReview : "同用户新触发 -> 原地合并证据"
    PendingReview --> DismissedByStaff : "管理点 [误报忽略]"
    PendingReview --> Executing : "管理点 [按建议执行] / [自定义/跳级 Modal]"

    Executing --> Executed : "全部步骤完成"
    Executing --> PartialFailed : "禁言或某帖 Archive RPC 失败"

    PartialFailed --> Executing : "管理点 [重试失败步骤]"
    PartialFailed --> Executed : "管理点 [标记人工接管]"

    Executed --> Revoked : "/风控 撤销"
```

#### 3.5.3 卡片控件与交互设计

所有组件与模态框使用三段式 `CustomId`（`mod:<action>:<caseId>`），并在交互模块标注 `ignoreGroupNames: true`；**每次回调入口必跑 `RuleEngine` 二次鉴权**（`RequireInGuild` → `MaintainerBypass` → `RequireRole(StaffRoleIds)`），并按 `CaseId` 加异步互斥锁防并发双击。

1. **待审卡片（`PendingReview`，`ReviewChannelId`）**：
   - 内容：单号 `Mod-xxxxx` + 嫌疑人 `<@UserId>` + 身份（OP / 非 OP）+ 当前有效违规次数与 7 天清零信息 + 触发规则 + 涉事帖列表 + 精简证据预览 + AI 预审结论（含反规避提示或降级提示）+ 推荐档位与将执行的动作预览。
   - 按钮行：
     - `✅ 按建议执行（第 N 档）`（`Success`）：按当前推荐档位与规则阶梯一键执行。
     - `⚙️ 自定义 / 跳级执行`（`Primary`）：弹出 **Modal**，支持填写：
       - 目标档位（1~6，默认预填推荐档位）
       - 自定义处罚原因（可选，留空沿用规则原因 + AI 摘要）
       - 自定义禁言时长（可选，如 `12h`、`3d`、`0` 表示不禁言，留空按档位默认）
       - 自定义帖子处理（可选，格式如 `优先归档 7d` / `锁帖 72h` / `不处理`，留空按 OP 档位默认）
     - `❌ 误报忽略`（`Danger`）：一键置为 `DismissedByStaff`，记录操作人。
     - `🔍 完整证据`（`Secondary`）：ephemeral 展示全部证据原文快照、跳转链接、幽灵删除存活秒数与 AI 工具调查轨迹。
2. **AI 放行灰卡（`DismissedByAi`，`AuditLogChannelId`）**：
   - 精简展示单号、用户、触发规则、AI 放行理由与工具调用摘要；
   - 按钮行：`⬆️ 人工捞回转审` + `🔍 完整证据`。点击捞回后状态流转为 `PendingReview`，往 `ReviewChannelId` 发送正式待审卡片，并原地把灰卡更新为「已被 `<@admin>` 转入人工审核」。
3. **部分失败橙卡（`PartialFailed`）**：
   - 逐项列出每一步结果（例如「✅ 禁言 12h 成功」「✅ 帖 A 优先归档成功」「❌ 帖 B RPC 超时」）；
   - 按钮行：`🔄 重试失败步骤`（复用同一 `SequenceId` 安全重跑未成功项）+ `✅ 标记人工接管` + `🔍 完整证据`。
4. **终态卡片（`Executed` / `DismissedByStaff` / `Revoked`）**：
   - 原地替换，移除所有写操作按钮（仅保留 `🔍 完整证据`）；
   - 展示审批人、生效档位、原因、DM 提醒结果（如「⚠️ DM 失败：用户已关闭私信，未发送公开提醒」）、逐帖 Archive RPC 结果及完整操作时间线；若 `AuditLogChannelId != ReviewChannelId`，同步刷新日志频道中的状态卡。

---

### 3.6 处罚阶梯、执行器与脱敏公示

#### 3.6.1 处罚阶梯映射表

| 档位 | 非 OP 处罚 | OP 附加处罚（全部涉事 OP 帖） | 脱敏公示 |
|---|---|---|---|
| 第 1 档 | DM 提醒（失败仅在管理卡注明）+ 记账 | 优先归档 6h（`ArchiveImmediately=true`, `OnlyExtendExpiration=true`） | 不公示 |
| 第 2 档 | 禁言 1h + 记账 | 优先归档 12h | 公示 |
| 第 3 档 | 禁言 6h + 记账 | 优先归档 24h | 公示 |
| 第 4 档 | 禁言 12h + 记账 | 优先归档 48h | 公示 |
| 第 5 档 | 禁言 18h + 记账 | 归档并锁帖 24h（`OnlyExtendExpiration=true`） | 公示 |
| 第 6 档及以上 | 禁言 24h + 记账 + 管理卡高亮人工复核 | 归档并锁帖 72h + 管理卡提示评估取消发帖权限 | 公示 |

#### 3.6.2 违规账本与 7 天清零（`Ledger/ViolationLedgerService.cs`）

- 持久化到 `DocumentStore<ViolationLedgerDocument>`，保存全量 `ViolationRecord`（撤销或清零均软标记，保留审计溯源）。
- **有效次数纯函数重算**：
  - 取该用户 `IsRevoked == false` 且 `ExecutedAt > LastManualResetAt` 的全部记录按 `ExecutedAt` 升序扫描；
  - 若相邻两条间隔 `> CleanResetDays(7d)`，前面的计数清零从后一条重新起算；
  - 若最新一条距当前时间 `> CleanResetDays(7d)`，当前有效次数 = 0；
  - 下次推荐档位 = `Math.Min(6, ActiveStreakCount + 1)`；若活跃链条中曾出现管理员跳级处罚（`EffectiveTier > ActiveStreakCount`），在管理审批卡片额外提示「最近一次曾跳级至第 X 档」供参考。

#### 3.6.3 脱敏处罚公示卡片（`PublicityChannelId`）

- **信息保护约束**：
  - 严禁出现任何管理员 ID / 名称；
  - 严禁出现内部审计单号（`Mod-xxxxx`）、AI 预审文字与工具轨迹；
  - **严禁出现具体涉事帖子链接 `<#ThreadId>`**。
- 展示内容示例：
  - 标题：`### 论坛秩序处罚公示`
  - 被处罚用户：`<@TargetUserId>`
  - 违规类型：对外规范名称（如「非 OP 同贴重复刷屏」「非 OP 跨贴连续扫楼」「OP 高频恶意自顶」「OP 幽灵顶帖」「反规避违规」）
  - 处罚内容：`禁言 6 小时` +（若有 OP 附加处罚）`涉事帖子（3 个）已优先归档 24 小时` / `涉事帖子（1 个）已归档并锁帖 24 小时`
  - 备注：当前 7 日内累计第 N 次违规；连续 7 天无新违规后计数自动清零（第 1~5 档附下次升级提醒）。

---

### 3.7 管理斜杠命令（`/风控`）

统一走 `RuleEngine`：`RequireInChannel(StaffCommandChannelId)`（配置非 0 时）→ `MaintainerBypass` → `RequireRole(StaffRoleIds)`。

| 命令 | 参数 | 行为 |
|---|---|---|
| `/风控 查询` | `<用户>` | ephemeral 展示当前有效违规次数、距离 7 天清零剩余时间、近期处罚/撤销/清零记录及关联单号 |
| `/风控 处罚` | `<用户> <档位(1~6)> <原因> [涉事帖子] [OP附加处罚] [自定义禁言时长] [自定义帖处理] [自定义帖时长]` | 创建 `Source = ManualCommand` 的 `ModerationCase` 并直接走 `EnforcementExecutor`：支持多帖（空格/逗号分隔 ID/提及/链接）、支持覆盖禁言时长与优先归档/锁帖时长（覆盖反规避条款）；完成后往 `ReviewChannelId` / `AuditLogChannelId` 留终态卡，按档位发脱敏公示 |
| `/风控 撤销` | `<记录ID> <原因> [解除禁言=false]` | 软撤销账本记录并重算有效次数；可选同步解除 Discord 禁言；若关联 `ModCase`，原地刷新原审单卡片至 `Revoked` 并追加撤销日志（不自动解档帖子，提示可配合 `/锁帖 解锁` / `/优先归档 移除`） |
| `/风控 清零` | `<用户> <原因>` | 更新该用户的 `LastManualResetAt`（不硬删历史记录），清零当前有效违规计数，并在日志频道留痕 |

#### 维护与 LLM 斜杠命令（`/维护` 与共享 `/llm配置`）

| 命令 | 来源 / 权限 | 行为 |
|---|---|---|
| `/维护 编辑配置` | `Moderation`；已有配置：`RequireInChannel(StaffCommandChannelId)`（非 0 时）→ `MaintainerBypass` → `RequireRole(StaffRoleIds)`；无配置：`RequireMaintainer` | 公开展示本服务器 `GuildConfigs[guildId]` 面板（带 `AllowedMentions.None` 避免提及刷屏）：开启 `AllowModifyByInteraction` 时创建 `SessionManager` 会话（前缀 `modcfg`），支持编辑身份组、监控论坛白名单、管理与输出频道及 4 组规则阈值/恢复默认，点「应用」经二次鉴权后通过 `ConfigLoader.TryUpdate` 原子落盘并记 `Audit.ConfigEditor`；关闭 `AllowModifyByInteraction` 时直接渲染只读预览 |
| `/llm配置 编辑` | `Lunarium.Bot.AI.Interaction`；仅维护者（`RequireMaintainer`） | 公开展示通用 `AiConfig` 运行参数编辑面板（开关、`BaseUrl`、模型、思考力度、超时、重试，热生效；关闭 `AllowModifyByInteraction` 时只读预览；绝不暴露或改写 `ApiKeyFile` 路径） |
| `/llm配置 状态` | `Lunarium.Bot.AI.Interaction`；仅维护者 | ephemeral 展示当前 LLM 参数、密钥文件可读状态与实际生效密钥来源，不回显密钥内容 |
| `/llm配置 设置密钥` / `清除密钥` | `Lunarium.Bot.AI.Interaction`；仅维护者 | 设置或清除进程内存中的运行期 AI Key（含运维频道启动缺 Key 入口按钮 `ai:key:entry`） |
| `/llm配置 重载密钥` / `覆盖密钥` | `Lunarium.Bot.AI.Interaction`；仅维护者（`覆盖密钥` 另需 `AllowModifyByInteraction == true`） | 校验重读或以 `0600` 权限原子覆写已配置的 `AiConfig.ApiKeyFile`，成功后清除运行期覆盖使其立即生效 |

---

## 4. 工程目录与代码规范约束

### 4.1 项目目录规划

```text
src/
├── Lunarium.Bot.AI/
│   ├── Agent/                              # [新增] IAiAgentRunner, AiToolDefinition, AiAgentRequest, AiAgentResult
│   ├── DeepSeek/
│   │   ├── DeepSeekResponsesTransport.cs   # [新增] 复用的 HTTP + 重试 + Key 传输层
│   │   ├── DeepSeekAgentRunner.cs          # [新增] 多轮工具调用与思考模式 reasoning 回传实现
│   │   ├── DeepSeekResponsesClient.cs      # [微调] 复用 Transport，IAiClient 行为不变
│   │   ├── ResponsesWireModels.cs          # [扩展] 支持 tools / tool_choice / function_call / reasoning 输入输出
│   │   └── AiJsonContext.cs                # [扩展] 注册新增 Wire 类型
│   └── DependencyInjection/
│       ├── AiConfig.cs                     # [新增] 面向 appsettings.json 的公共 AI 配置模型
│       ├── AiOptions.cs                    # [扩展] 新增 ApiKeyFile
│       ├── IAiOptionsAccessor.cs           # [新增] 静态 IOptionsMonitor / 动态 AiConfig 适配抽象
│       ├── InMemoryAiKeyProvider.cs        # [扩展] 支持密钥文件热读与 GetActiveKeySource()
│       └── ServiceCollectionExtensions.cs  # [扩展] 自动注册 IAiAgentRunner + 动态 AiConfig 重载
└── Lunarium.Bot.Moderation/                # [新增项目]
    ├── Lunarium.Bot.Moderation.csproj
    ├── DESIGN.md
    ├── Program.cs
    ├── LogConfigurator.cs
    ├── ModerationBot.cs
    ├── appsettings.template.json
    ├── Model/
    │   ├── ConfigModel.cs                  # ModerationConfig : BotConfig<GuildConfig> + AiConfig
    │   ├── ModerationCaseModel.cs
    │   ├── ModerationEnums.cs
    │   ├── ViolationLedgerModel.cs
    │   ├── MessageCacheModel.cs
    │   └── ModerationJsonContext.cs
    ├── Detection/
    │   ├── MessageAnalyzer.cs              # 低信息量、纯 GIF/附件/转发、StrictKey、2 分钟 burst 合并
    │   ├── ForumMessageCache.cs            # 24h 双索引滑窗缓存 + DirtyDebouncer 流式原子落盘
    │   ├── ScriptPatternDetector.cs        # 确定性脚本节律检测（规则引擎与 AI 工具共用）
    │   ├── MessageDeleteTracker.cs         # 保留删消息记录 + ≤10s 低信息量短删 AuditLog 与秒删脚本侦测
    │   └── RuleDetectionEngine.cs          # 6 条规则 + 全员独立脚本规则
    ├── Jobs/
    │   ├── CacheMaintenanceJob.cs          # Lunarium.Scheduler：每 10 分钟清理滑窗缓存
    │   └── ModerationCaseArchiveJob.cs     # Lunarium.Scheduler：每 30 分钟归档超 7 天终态单据
    ├── Triage/
    │   ├── ModerationTriagePrompts.cs      # 恒定系统指令（含新试行规范全文）
    │   ├── ModerationTriageTools.cs        # 4 个纯缓存只读工具
    │   ├── TriageVerdict.cs                # 结构化裁决模型
    │   └── ModerationTriageService.cs      # 有界队列 Worker + AI 调用 + 降级兜底
    ├── Workflow/
    │   └── ModerationWorkflowService.cs    # 规则触发 -> Triage -> AutoNotify / 卡片流转与合并编排
    ├── Enforcement/
    │   ├── PunishmentTierTable.cs          # 8 档处罚阶梯映射与自定义覆盖解析
    │   ├── ArchiveRpcClient.cs             # 封装 LocalHttpClient + RpcConfig.Remote["Archive"]
    │   ├── DiscordEnforcementGateway.cs    # Discord REST 提醒/禁言/公示隔离接口与实现
    │   ├── ViolationLedgerService.cs       # 违规账本 + 7 天清零纯函数重算
    │   ├── ModerationCaseLocalData.cs      # 单据独立 JSON 文件读写 + 活跃/归档移动
    │   ├── ModerationCaseStore.cs          # 单据仓库内存索引 + 发号器 + 单据级互斥锁
    │   └── EnforcementExecutor.cs          # 幂等步骤执行器 + 断点重试 + 脱敏公示
    ├── Component/
    │   ├── ModerationCardBuilder.cs        # 审批卡 / AI 放行灰卡 / 终态卡 / 完整证据 / 脱敏公示卡
    │   └── ModerationModalBuilder.cs       # 自定义理由 / 跳级执行 Modal
    ├── InteractionSession/
    │   └── ModerationConfigEditorSession.cs # /维护 编辑配置 会话草稿、并发互斥与面板渲染（modcfg）
    └── AppInteraction/
        ├── StaffGuard.cs                   # 统一 RuleEngine 规则构造
        ├── MaintainCommands.cs             # /维护 编辑配置（/llm配置 由 Lunarium.Bot.AI.Interaction 提供）
        ├── ConfigEditorModule.cs           # modcfg:*:* 配置编辑器按钮 & Modal 交互（二次鉴权 + TryUpdate）
        ├── ModerationButtonModule.cs       # 按钮 & Modal 交互（ignoreGroupNames: true + 二次鉴权）
        └── ModerationCommands.cs           # /风控 查询 | 处罚 | 撤销 | 清零
```

### 4.2 仓库编码铁律（[project_style.md](../../project_style.md)）

- 全项目禁止 `.ConfigureAwait(false)`；
- 日志异常始终作为第一个参数且必须带定位键（`GuildId` / `CaseId` / `UserId` / `ThreadId`）；
- 所有 Discord REST 调用一律走 `RateLimitedExecutor` + `DiscordRetryPolicy.HttpRetryPolicyConfig`；
- `DocumentStore<T>` 持久化（违规账本/脚本档案）遵守「锁内构文档 + `Set`、锁外 `FlushAsync`」；消息滑窗缓存（`ForumMessageCache`）改用锁内构快照 + 锁外流式原子写入 `DocumentStore/ModerationMessageWindow.json`（3 分钟防抖），避免 5 MB 级文档经 `DocumentStore` 往返深拷贝触发 LOH 抖动与双份内存驻留；单据仓库使用每单据独立文件 + 临时文件原子改名；
- 所有组件/模态交互均标注 `ignoreGroupNames: true` 并做 `RuleEngine` 二次鉴权；
- `appsettings.json` 不入库，仅维护 `appsettings.template.json`；
- 优雅停机顺序：停止接收 Gateway 事件 → 排空 Triage / Enforcement 在途任务 → 刷新持久化（CaseStore / Ledger / MessageCache / GhostTracker）→ 停止 Discord 客户端 → 释放私有 DI 容器。

---

## 5. 分阶段实施路线

1. **Phase 1 — `Lunarium.Bot.AI` Agent 扩展与测试**
   - 实现 `IAiAgentRunner`、`DeepSeekResponsesTransport`、`DeepSeekAgentRunner` 与 `ResponsesWireModels` 扩展；
   - 补全 `tests/` 单元测试（多轮工具调用、思考模式 `reasoning` 回传、工具异常自恢复、超过 `MaxTurns` 的 `tool_choice="none"` 强制收口、前缀结构校验），确认 `Lunarium.Bot.Ticket` 编译零回归。
2. **Phase 2 — `Lunarium.Bot.Moderation` 检测与缓存核心**
   - 搭建项目骨架、`ConfigModel`、`MessageAnalyzer`、`ForumMessageCache`、`GhostBumpTracker`、`RuleDetectionEngine`；
   - 编写覆盖全边界的单元测试（非 GIF 附件/转发豁免、Klipy/Tenor GIF、纯贴纸 `StrictKey`、2 分钟连发回溯撤销、10 分钟冷场自顶、30m 删消息 + 10m 补发豁免、Pending 单合并去重）。
3. **Phase 3 — AI 预审、账本与幂等执行器**
   - 实现 4 个纯缓存工具、`ModerationTriageService`、`ViolationLedgerService`（7 天清零 & 撤销重算）、`ArchiveRpcClient`、`ModerationCaseStore` 与 `EnforcementExecutor`；
   - 端到端冒烟验证：AI 降级、`PartialFailed` 复用同一 `SequenceId` 幂等重试、对接真实 `ArchiveRpcServer` 联调。
4. **Phase 4 — 卡片流转、按钮/Modal 交互与 `/风控` 命令**
   - 实现 `ModerationCardBuilder` / `ModerationModalBuilder`、`ModerationButtonModule`、`ModerationCommands` 与 `ModerationBot` 生命周期；
   - 接入 `Lunarium.Bot.slnx`（如确认），全量 `0 Warning / 0 Error` 编译 + 测试全绿。

---

## 6. 2026-12-24 生产增强：MAGI 合议庭、脚本专属档案与 Dismiss 通知短卡

1. **MAGI 合议庭（默认 `GuildConfig.TriageMode = MagiCouncil`，支持 `/维护 编辑配置` 热切换回 `Single`）**
   - 四个逻辑节点：`KANT-1`（义务论 · 规则底线）、`MILL-2`（伤害原则 · 社区生态）、`ARISTOTLE-3`（衡平法 · 语境与动机）、`SOLOMON-0`（中立终审中枢）。
   - `Lunarium.Bot.AI` 新增通用 `AiOutputFormat.JsonObject`（对应 `text.format.type = "json_object"`），使 R1、R2、SOLOMON-0 全程共用恒定 `Instructions` 与前置卷宗 KV Cache。
   - **R1 `1→2` 缓存预热**：先单独运行 `KANT-1` 预热前缀缓存，再并行盲审 `MILL-2` 与 `ARISTOTLE-3`。
   - **确定性卷宗预装 + 方案 B 声明式补证**：`MagiDossierBuilder` 预装触发点与最短冷却间隔的 ±5 上下文；R1 委员可声明最多 2 条只读补证请求（`get_thread_context` / `get_user_recent_messages`），由代码去重并经本服白名单校验后拼入公共补充查证卷宗，同步公开给 R2 与终审。
   - **条件交锋与 `AutoNotify` 3:0 全票锁**：仅在 R1 投票/反规避/脚本存在分歧、含 `Low` 置信度或产生有效补证时进入 1 轮 R2 交锋；`AutoNotify` 在 MAGI 模式下额外要求最终 **3:0 全票 Escalate** 且 `ScriptSuspected == false` 且 `AntiEvasionSuspected == false`。
   - **审单卡片与笔录**：主审计卡片显示票型与三人一句话核心意见 + `SOLOMON-0` 摘要，并附 `⚖️ 合议笔录` 按钮（ephemeral 展示完整 R1/补证/R2/少数派回应）。

2. **疑似脚本独立档案与 `3→4→6→8` 跳级**
   - 将 `TriageVerdict.ScriptSuspected` / `TriageSnapshot.ScriptSuspected` 从广义 `AntiEvasionSuspected` 拆出；规则命中 `ScriptPatternSuspected` 或 AI 标 `ScriptSuspected = true` 均视为脚本案件（永不自动执行，强制人工审批）。
   - 独立永久档案：`DocumentStore/ModerationScriptPenalties.json`（编号 `SP-XXXXX`，**不随常规 7 天清零**）；仅在管理员正式审批执行后幂等写入一次；`/风控 撤销 V-XXXXX` 自动联动软撤销关联的 `SP-XXXXX`；`/风控 查询` 同步展示脚本档案记录。
   - 推荐档位：`existingMaxTier = max(常规活跃最高档, 脚本档案未撤销最高档)` → `>=6`（或活跃 ≥6 次）建议 **8 档**；`>=4`（或活跃 ≥4 次）建议 **6 档**；有脚本前科或活跃 == 3 次建议 **4 档**；其余建议 **3 档**。

3. **AI `Dismiss` 管理频道极简跳转短卡片**
   - 当 AI 判定 `Dismiss` 且 `ReviewChannelId != 0 && ReviewChannelId != AuditLogChannelId` 时，先发送完整灰卡至 `AuditLogChannelId`，再往 `ReviewChannelId` 发送极简短卡片：`## [{触发类型}] - AI 已驳回触发: 判定为正常互动/误报` + 分隔线 + 日志频道灰卡跳转 URL。
   - 若管理员从日志频道点击「⬆️ 人工捞回转审」，同步原地编辑该短卡片并追加 `⬆️ 已由 <@actor> 人工捞回转审`。
