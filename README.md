# Lunarium.Bot 开发指南

> 本文件是仓库的架构事实来源。**新代码、重构与评审一律以 `src/Lunarium.Bot.Ticket` 为模板。**
> 功能进度以 `git log` 为准；本文只描述架构代际，不承诺某个 bot 的功能完成度。

## 1. 从哪里开始

### 1.1 三个层次

| 层次 | 位置 | 职责 |
| --- | --- | --- |
| 应用 | `src/Lunarium.Bot.*` | 各 bot 的业务实现，独立进程、独立部署 |
| 仓库内基础设施 | `src/Lunarium.Bot.Framework`、`src/Lunarium.Bot.AI`、`src/Lunarium.Bot.AI.Interaction` | Bot 通用基建、零 Discord 依赖 LLM 客户端与通用 `/llm配置` 交互桥接层 |
| 通用基础库（NuGet） | `Lunarium.Common`、`Lunarium.Logging`、`Lunarium.Scheduler` | 与 Discord 无关，独立仓库维护并发布 |

**参考实现**：`src/Lunarium.Bot.Ticket`。它是最新从头开发、且完整走通上述三层协作的项目。

### 1.2 判定“已是新标准”的硬判据

- `Program.cs` 约 100 行，只有四段职责（见 §2.2）
- 不手写 `new DiscordSocketClient(...)`，用 `AddDiscordSocketClient(...)`
- 不出现 `AuthUtils`，鉴权走 `RuleEngine.ValidateAsync(...)`
- 配置模型实现 `IValidatableObject`，读写走 `ConfigLoader<T>`
- 消息用 `MessagePrefab` / `ModalWindowPrefab`，不手拼 `EmbedBuilder`
- 日志有独立的 `LogConfigurator.cs`，且有审计分流
- 引用 `Lunarium.Bot.Framework`，不引用已删除的 `Lunarium.Bot.Extensions`、`Lunarium.Bot.Logger`、`Lunarium.Bot.Scheduler`

### 1.3 项目状态

| 项目 | 类型 | 架构状态 | 说明 |
| --- | --- | --- | --- |
| `Lunarium.Bot.Ticket` | 应用 | ✅ 标准 | 参考实现；工单提交 / 审批 / 归档 / LLM 建议（`/llm配置`）/ 自动通过 / 安抚，采用 `BotConfig<T>` + `AiConfig`，已接入 `HealthMonitor` |
| `Lunarium.Bot.Moderation` | 应用 | ✅ 标准 | 论坛防刷屏与反恶意顶帖风控；采用 `BotConfig<T>` + `AiConfig`（`/llm配置`）+ `RpcConfig` 与多轮 AI 预审 Agent，已接入 `HealthMonitor` |
| `Lunarium.Bot.HealthMonitor` | 应用 | ✅ 标准 | 宿主机与 Bot 健康监控、通用附属面板托管（`/api/health/panel`）、systemd 只读诊断、展示板与告警中心；采用 `BotConfig<T>` + `RpcConfig.Local` |
| `Lunarium.Bot.PgSqlMonitor` | 应用 | ✅ 标准（无 Discord） | PostgreSQL 17 轻量只读性能与健康监控探针（`pg_monitor` + `pg_stat_statements` + 备份/SSL 巡检），经 `HealthMonitor` 托管独立 Embed 面板与告警 |
| `Lunarium.Bot.Framework` | 共享库 | ✅ 标准 | 仓库内 bot 基础设施的唯一来源（原 `Lunarium.Bot.Extensions`） |
| `Lunarium.Bot.Proto` | 共享库 | ✅ 标准 | 跨 Bot 内部 HTTP RPC 与健康上报强类型协议及源生成 JSON 上下文 |
| `Lunarium.Bot.AI` | 共享库 | ✅ 标准 | DeepSeek Responses 推理客户端（单次 `IAiClient` + 多轮工具调用 `IAiAgentRunner`），含公共 `AiConfig`、密钥文件与热更新 |
| `Lunarium.Bot.AI.Interaction` | 共享库 | ✅ 标准 | `Framework` × `AI` 交互桥接层：通用 `/llm配置`（编辑 / 状态 / 设置·清除·重载·覆盖密钥）与缺 Key 运维频道入口按钮 |
| `Lunarium.Bot.Archive` | 应用 | ✅ 标准 | 论坛 / 线程自动归档、优先归档、置顶监控、临时锁帖与本机 RPC 服务端；采用 `BotConfig<T>` + `RpcConfig.Local`，已接入 `HealthMonitor` |
| `Lunarium.Bot.DataCenter` | 应用 | ✅ 标准 | 数据采集 / 分词 / PostgreSQL 持久化 / 每日活动分析；采用 `BotConfig<DataCenterGuildConfig>` 单文件配置 + 结构化 `DatabaseConfig`、`RuleEngine`、`ComponentBuilderV2` / `MessagePrefab`，已全面接入 `HealthMonitor`（7 项 `LunariumScheduler` 任务与运行期故障事件） |
| `Lunarium.Bot.StarHopping` | 应用 | ✅ 标准 | 星图入口面板机器人：发布常驻面板（领取「星辉」身份组 / 本频道与 DM 拉起 StarHopping Activity）、全局黑名单（含限时到期清理、身份组回收）与入口频道自动删除守卫；采用 `BotConfig<GuildConfig>`、`MessagePrefab` / `ComponentBuilderV2`、`RuleEngine`、`LunariumScheduler`、`HealthMonitor` |
| `Lunarium.Bot.SearchBot` | 应用 | ⚠️ 旧架构 | NuGet Discord.Net 3.18.0 + 仓库内 Logger / Scheduler；仍在开发 |
| `Lunarium.Bot.Lum` | 应用 | 🧪 本机实验 | 已入库，`slnx` 中已登记；已迁移至 `BotConfig<T>` 单文件配置与标准宿主契约（无 AI/RPC） |
| `Lunarium.Bot.Logger` / `Lunarium.Bot.Scheduler` | 遗留副本 | 🗑 已删除 | 2026-10-29 移除；`SearchBot` 仍引用它们，**当前无法编译**（待迁移到 NuGet） |
| `ReleaseBot` / `VoteBot` / `LunariumProxy` | 应用 | 🗑 已移出 | 2026-10-29 移出仓库：源码见提交 `97d4c89`；`LunariumProxy` 未曾入库（现位于 `~/Projects/LunariumProxy`） |
| 旧 SearchBot 副本 | 应用 | ❌ 废弃 | 仓库根目录 `LunariumBot.Net.SearchBot/`，已停止维护并移除中 |

> **命名**：本机仓库目录仍叫 `LunariumBot.Net`，但解决方案、项目、命名空间已统一为 `Lunarium.Bot`。代码里出现 `LunariumBot.Net.*` 即表示停留在停工前的旧命名。

## 2. 架构标准（Ticket 范式）

### 2.1 进程模型

所有 bot 都是 Generic Host 应用：`Program.Main` 只负责装配，业务实现在实现 `IHostedService` 的 `*BotService` 中，由 Host 管理启动、停止与优雅关机。

- `HostOptions.ShutdownTimeout = 120s`（归档、下载等长任务需要排空时间）
- `StopAsync` 必须：取消事件订阅 → 停掉后台任务 → `StopAsync` Discord 客户端 → 释放私有 DI 容器
- 全局异常兜底：`AppDomain.UnhandledException` + `TaskScheduler.UnobservedTaskException`

### 2.2 `Program.cs` 四段式

```csharp
public static async Task Main(string[] args)
{
    // ① 日志引导（失败时退回 Console）
    var rootLogger = LogConfigurator.Initialize();

    // ② 环境准备：代理（Bot Token 在 BotService 内通过 DeployerConfig.BotTokenFile > 环境变量解析）
    var proxyUrl = ProxyUrl.FromEnvironment();

    // ③ Host 装配（只注册日志与 BotService）
    var host = Host.CreateDefaultBuilder(args)
        .ConfigureLogging((_, logging) => logging.AddLunariumLogger(rootLogger))
        .ConfigureServices(services => services
            .Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(120))
            .AddHostedService<TicketBotService>(_ =>
                new TicketBotService(rootLogger, proxyUrl)))
        .Build();

    // ④ 全局异常兜底，然后 RunAsync
    await host.RunAsync();
}
```

约束：

- 主机 DI 容器**只放**日志与 `IHostedService`；业务对象一律进私有容器
- 代理从环境变量读，Bot Token 从独立密钥文件（`DeployerConfig.BotTokenFile`）或环境变量读，均不写进配置文件
- 结束时 `await ((IAsyncDisposable)rootLogger).DisposeAsync()`，确保日志落盘

### 2.3 双层 DI

**主机容器**（`Program.cs`）：日志、Host 选项、BotService 本身。

**私有容器**（`*BotService.ConfigurePrivateServices`）：该 bot 的全部运行时依赖。注册顺序即释放逆序，推荐：

```csharp
new ServiceCollection()
    .AddSingleton(logger)                    // 已带 RootContext 前缀
    .AddSingleton<ConfigLoader<TConfig>>()   // 业务配置
    .AddDiscordSocketClient(proxyUrl, cfg => ...)
    .AddInteractionService()
    .AddDiscordLogAdapter()                  // 以下均为可选能力
    .AddStatusNotifier()
    .AddCommandSynchronizer()
    .AddHealthMonitor<TConfig>()             // 新标准从主配置读取；旧项目用无参 AddHealthMonitor()
    .AddSessionManager()
    // ↓ 业务单例
    .AddSingleton<XxxService>()
    .BuildServiceProvider();
```

- `ConfigLoader<T>`、`KeyValueStore` 等被业务服务依赖的对象必须注册在业务单例**之前**
- `InteractionService` 的模块加载与交互执行都要传 `_privateServices`，保证命令模块能解析到业务服务
- 私有容器用 `BuildServiceProvider()` 创建，`StopAsync` 中显式 `DisposeAsync`

### 2.4 配置：`ConfigLoader<T>`

**文件分工**

| 模式 | 文件 | 内容 | 是否入库 |
| --- | --- | --- | --- |
| 新标准（`Ticket` / `Archive` / `Moderation` / `HealthMonitor` / `DataCenter` / `_template`） | `appsettings.json` | 继承 `BotConfig<TGuildConfig>` 的完整单文件配置（`DeployerConfig` / `HealthConfig` / `RpcConfig` / `GuildConfigs`，AI Bot 另含 `AiConfig`） | 否，只提交 `appsettings.template.json` |

> **密钥规范**：Bot Token、AI API Key、RPC 内部 Token 均禁止写入 `appsettings.json`。新标准统一按「独立密钥文件（`DeployerConfig.BotTokenFile`、`AiConfig.ApiKeyFile`、`RpcConfig.*AuthTokenFile`，由 `SecretFileReader` 按 4 KB 上限读取并自动 Trim）→ 环境变量」解析（`BotTokenFile` 须为绝对路径，文件不存在时自动回落环境变量）；AI Key 另支持运行期内存注入（`IAiKeyConfigurator`）。

**读取规则**

- 严格 JSON：属性名大小写不敏感，**未知键直接报错**（防止“配了却不生效”）
- 定位顺序：`Directory.GetCurrentDirectory()` → `AppContext.BaseDirectory`，兼容 `dotnet run` 与发布后启动
- 启动时校验失败即抛 `ConfigValidationException`，**这是预期行为**，不要吞掉

**模型约束（新标准基类 `BotConfig<TGuildConfig>`）**

```csharp
public sealed class XxxConfig : BotConfig<GuildConfig>
{
    // 继承自 BotConfig<GuildConfig>：
    //   DeployerConfig（DeployerIds / PrimaryMaintainerId / LogChannelId / AllowModifyByInteraction / BotTokenFile / BotTokenEnvVar / GetMaintainerIds() / ResolveRequiredBotToken()）
    //   HealthConfig  （Enabled / Host / Port，指向 Monitor 服务端）
    //   RpcConfig     （Local / Remote，强制环回地址校验与 AuthTokenFile > Env 解析）
    //   GuildConfigs  （Dictionary<ulong, GuildConfig>）

    public AiConfig AiConfig { get; set; } = new(); // 需要 LLM 时按需添加

    protected override IEnumerable<ValidationResult> ValidateAdditional(ValidationContext context)
    {
        foreach (var r in ConfigValidation.Check(AiConfig, nameof(AiConfig)))
            yield return r;
    }
}
```

- 新项目优先继承 `BotConfig<TGuildConfig>`；自定义根配置须为 `class` + 无参构造 + 实现 `IValidatableObject`
- 校验工具：`ConfigValidation.Check` / `CheckIdList`，非零 ID 字段加 `[SnowflakeId]`
- `DeployerConfig.PrimaryMaintainerId` 与 `LogChannelId` 允许为 `0`（本地开发时 `Notifier` 静默跳过通知）
- 业务规则写在模型自己身上，`ConfigLoader<T>` 不含任何业务判断

**写回契约**

| 成员 | 语义 |
| --- | --- |
| `Value` | 当前快照，整对象替换，读取无需加锁 |
| `TryUpdate(Action<T>)` | 以**磁盘当前内容**为基线修改 → 校验 → 原子写回（临时文件 + Move）；失败返回错误列表且文件不变 |
| `TryReload()` | 从磁盘重载；失败保留旧配置，返回 `false` |
| `OnConfigApplied(T)` | 派生类覆写，用于重建派生状态（如重设定时器、刷新频道集合） |
| `Validate(T)` | 离线校验候选配置（测试 / `--check-config`） |

- **禁止**直接修改 `ConfigLoader.Value` 上的属性——会绕过校验与写回
- 所有写回必须走 `TryUpdate`，它天然支持“手工改文件 + 运行期更新”共存

### 2.5 鉴权：`RuleEngine`

```csharp
var failure = await RuleEngine.ValidateAsync(
    Context,
    new BaseRuleSet.MaintainerBypass(deployerIds),
    new BaseRuleSet.RequireInGuild(guildIds),
    new BaseRuleSet.RequireAdminRole(adminRoleIds));

if (failure is not null)
{
    await FollowupAsync(components: failure, ephemeral: true);
    return;
}
```

- 返回 `null` 表示通过；返回 `MessageComponent` 表示失败，直接回给用户
- 顺序语义（**先命中先返回**）：`Bypass` → 放行；`Fail` → 拒绝；`Success` → 继续
- 因此顺序固定为：**绕过规则 → 环境约束 → 权限规则**
- 内置规则：`RequireAdminUser`、`RequireAdminRole`、`RequireRole`、`RequireInGuild`、`RequireInAnyGuild`、`RequireInChannel`、`RequireMaintainer`、`MaintainerBypass`
- 交互与文本消息两条路径都支持（`IAuthRule` / `IMsgBasedAuthRule`）
- 交互命令在 `BeforeExecuteAsync` 里 `DeferAsync(ephemeral: true)`，鉴权失败用 `FollowupAsync` 回复

### 2.6 交互会话：`SessionManager`

用于跨多次交互的表单 / 面板（如配置编辑器）：

- 注册：`AddSessionManager(alphabet, expiresHours)`，默认 `Alphabet.Base` + 1 小时
- 会话继承 `BaseInteractionsSession<TContext>`，实现 `Scope`、`Render()`
- `CustomId(action)` 统一生成 `scope:action:sessionId`，不要手拼
- 回调用 `HasPrefixSessionId.TryParse` 解析，并校验 `Context.User.Id` 是否为会话创建者
- 过期即失效；`RefreshExpiration` 可在有效操作后延长

### 2.7 消息与模态窗：Prefab

- `MessagePrefab`：`AnyFail` / `AnySuccess` / `AnyNotifier` / `AuthFail` / `FunctionFail` / `ConfigFail` / `OperateSuccess` / `EntryKey` / `AfterEntryKey`
- `ModalWindowPrefab`：`SingleTextField` / `MultiRoleSelectField` / `ChannelSelectField`
- 新代码使用 Component V2（`ComponentBuilderV2` + `TextDisplay`），不受 Embed 描述 4096 字符限制
- 旧项目里的 `EmbedUtils` / `GeneralEmbedBuilder` 不再扩散，改到时顺手替换

### 2.8 日志：`LogConfigurator` 与审计分层

日志配置是**每个 bot 自己的一份 `LogConfigurator.cs`**，不进 Framework（各 bot 的 sink 与上下文不同）。

- 定义 `RootContext` 常量（如 `"TicketBot"`），私有容器注册的 logger 已带此前缀
- 各服务 `ForContext("TicketService.Xxx")` 会被拼成 `RootContext.TicketService.Xxx`
- 审计分流：`AuditOnlyPrefixes`（只写 Audit）与 `SharedAuditPrefixes`（Audit + Runtime）
- 过滤器按 `StartsWith` 匹配且**区分大小写**，必须写完整路径，不能只写中间段
- 默认 sink：`Logs/Runtime`、`Logs/Audit`、`Logs/EW/Error`、`Logs/EW/Warning`、Console
- 级别可用 `FILE_LOG_LEVEL` / `CONSOLE_LOG_LEVEL` 覆盖
- 详细语义与踩坑见 [`LUNARIUM_LOGGING.md`](./LUNARIUM_LOGGING.md)

### 2.9 可选能力

| 能力 | 注册方法 | 说明 |
| --- | --- | --- |
| Discord 日志桥接 | `AddDiscordLogAdapter()` | `_client.Log += _adapter.Handle` |
| 上线 / 重连 / 审计通知 | `AddStatusNotifier()` | `Notifier.SendLoginNotificationAsync` / `ReConnect` / `SendAuditMessageTo*` / `SendKeyEntryMessageAsync` |
| 文本命令 | `AddCommandSynchronizer()` | `重新注册` / `在本服务器重新注册`；支持单维护者或 `IReadOnlySet<ulong>`（`DeployerConfig.GetMaintainerIds()`） |
| 健康监控 | `AddHealthMonitor<TConfig>()` / `AddHealthMonitor()` | 新标准从主配置 `IBotConfig.HealthConfig` 读取目标 Monitor 地址、端口与 `AuthTokenFile`（`Enabled` 默认关闭），提供心跳/Job/Incident 自动上报、优雅停机报备以及 Monitor 不可用时的 `HealthFallbackConfig` 本地通知回退；无参重载保留兼容旧项目 `appsettings.health.json` |
| 交互会话 | `AddSessionManager()` | 见 §2.6 |
| LLM | `AddLunariumAi(proxyUrl, ...)` | 见 §3.2；支持静态 `Action<AiOptions>` 与动态 `Func<IServiceProvider, AiConfig>`；未配置 Key 时 `IsAvailable == false`，调用方需降级 |
| LLM 交互维护 | `AddLunariumAiInteraction<TConfig>()` + `AddLunariumAiInteractionModulesAsync(...)` | 见 §3.2.1；零样板提供 `/llm配置` 六项运维命令（含交互编辑、热重载与 `0600` 原子覆写密钥文件）与启动缺 Key 入口按钮 |

## 3. 共享库

### 3.1 `Lunarium.Bot.Framework`（仓库内）

Bot 基础设施的唯一来源。按目录划分：

| 目录 / 类型 | 内容 |
| --- | --- |
| `Configuration/` | `ConfigLoader<T>`、`BotConfig<TGuildConfig>`、`IBotConfig`、`DeployerConfig`、`SecretFileReader`、`ConfigFilePaths`、`ConfigValidation`、`ConfigValidationException`、`JsonConfigOptions`、`SnowflakeIdAttribute` |
| `AuthRuleEngine/` | `RuleEngine`、`IAuthRule` / `IMsgBasedAuthRule`、`BaseRuleSet`、`MaintainerIds`、`ValidateResult` |
| `Interaction/` | `SessionManager`、`BaseInteractionsSession<T>`、`IInteractionSession`、`CustomId`、`HasPrefixSessionId` |
| `Health/` | `HealthMonitor`、`HealthReporter`、`HealthConfig`、`HealthFallbackConfig`、`HealthFallbackSink`、`HealthJobContext`、`LinuxCgroupProbe`、`HealthMonitorConfig`（旧独立文件兼容） |
| `Notifications/` | `IDiscordNotificationSender`、`DiscordNotificationSender`、`IOpsAlertNotifier`、`OpsAlertNotifier`、`OpsAlertCardBuilder`、`OpsAlertPayload`（统一运维告警卡片与 Monitor 不可用时的直连回退发送通道） |
| `LocalHttp/` | `LocalHttpServer`、`LocalHttpClient`、`IdempotencyGate`、`RpcConfig`（`LocalRpcServerConfig` / `RemoteRpcTargetConfig`），本机环回 HTTP 进程间 RPC |
| 根目录 | `ServiceCollectionExtensions`（`AddDiscordSocketClient` / `AddInteractionService` / `AddDiscordLogAdapter` / `AddStatusNotifier` / `AddCommandSynchronizer` / `AddHealthMonitor` / `AddSessionManager`） |
| 消息 | `MessagePrefab`、`ModalWindowPrefab`、`Notifier`、`SelectMenuOption` |
| 其他 | `CommandSynchronizer`、`DiscordLogAdapter`、`RateLimiterExtensions`、`RetryPolicy`、`TypeExtensionMethod`、`OpenAPI/` |

依赖：`Lunarium.Common`、`Lunarium.Logging`、`Lunarium.Scheduler`、`Polly`、`System.Threading.RateLimiting`，以及 vendored Discord.Net（依赖其 `InternalsVisibleTo`，见 §7）。

> 版本统一由 `src/Directory.Packages.props` 管理（Common / Logging / Scheduler 与各项目一致）；本机上游源码可能领先于锁定的 NuGet 版本。

### 3.2 `Lunarium.Bot.AI`（仓库内）

基于 DeepSeek Responses API 的 LLM 推理与工具调用 Agent 客户端（零 Framework / Discord.Net 依赖）：

- **单次推理**：`IAiClient.CompleteAsync` 与按 JSON Schema 反序列化的扩展方法（保持无状态、单次、非流式）
- **多轮工具调用 Agent**：`IAiAgentRunner.RunAsync<T>` + `AiToolDefinition`（支持思考模式 `reasoning` 原样回传、前缀 KV Cache、工具异常回喂自恢复、满轮次 `tool_choice="none"` 强制结构化收口）
- **配置与热更新**：公共配置模型 `AiConfig`（仅实现 BCL `IValidatableObject`，可直接嵌入各 Bot 的 `appsettings.json`）；通过 `services.AddLunariumAi(proxyUrl, sp => sp.GetRequiredService<ConfigLoader<TConfig>>().Value.AiConfig)` 实现免重启配置热更新（静态 `Action<AiOptions>` 重载保持兼容）
- **密钥解析优先级**：显式 `AiOptions.ApiKey` > 运行期内存注入（`IAiKeyConfigurator`）> 密钥文件（`ApiKeyFile`，每次按 4 KB 上限热读并 Trim）> 环境变量（默认 `DEEPSEEK_API_KEY`）；可通过 `IAiKeyProvider.GetActiveKeySource()` 查询当前生效来源
- **明确不做**：长会话持久化、MCP 客户端、流式输出、本地 token 估算

#### 3.2.1 `Lunarium.Bot.AI.Interaction`（`Framework` × `AI` 交互桥接层）

为所有接入 AI 的 Bot 提供即插即用的运维交互（保持 `AI` 零 Discord.Net 依赖，同时避免非 AI Bot 被拖入 `Tokenizers.DotNet` / `Sqlite` 原生依赖）：

- **接口与注册**：根配置实现 `IAiConfigHost`（继承 `IBotConfig` 并暴露 `AiConfig`），私有容器注册 `.AddLunariumAiInteraction<TConfig>()`，启动时调用 `await _interactions.AddLunariumAiInteractionModulesAsync(_privateServices)`，就绪时可选调用 `_aiKeyEntryNotifier.NotifyIfKeyMissingAsync(...)`。
- **顶层命令组 `/llm配置`**（全部严格 `RequireMaintainer`）：`编辑`（公开交互面板，仅编辑 6 项运行时参数并热生效；`AllowModifyByInteraction == false` 时只读预览；绝不暴露或修改 `ApiKeyFile` 路径）、`状态`、`设置密钥`（进程内存）、`清除密钥`、`重载密钥`（校验重读文件并清除运行期覆盖）、`覆盖密钥`（需 `AllowModifyByInteraction == true`，`0600` 原子覆写已配置的 `ApiKeyFile`）。

### 3.3 NuGet 基础库（独立仓库）

| 库 | 包 | 本机源码 |
| --- | --- | --- |
| Common | `Lunarium.Common` | `~/Projects/Lunarium.Common` |
| Logger | `Lunarium.Logging`、`.Hosting`、`.Configuration`、`.Http` | `~/Projects/Lunarium.Logging` |
| Scheduler | `Lunarium.Scheduler` | `~/Projects/Lunarium.Scheduler` |

- **Common**：零外部依赖、AOT 兼容。模块：`Lunarium.Common`（`Alphabet`）、`.UID`（`LocalSnowflake` / `NanoId`）、`.Debounce`（`DirtyDebouncer` / `CtsDebouncer` / 工厂）、`.Storage`（`KeyValueStore` / `DocumentStore<T>`）、`.Caching`（`LruCache` / `FifoCache` / `LfuCache`）、`.Collections`（`RingBuffer<T>`）、`.Net`（`ProxyUrl` / `EnvUrl`）、`EnvVar`
- **Logger**：`Lunarium.Logging` 命名空间；`Hosting` 提供 Host / MEL 桥接，`Configuration` 提供 `appsettings.json` 热更新，`Http` 提供 Seq / Loki Sink
- **Scheduler**：`Lunarium.Scheduler`，基于 Cronos，支持 DI 创建任务、同步 / 异步任务、按时区调度

> 三个库的给 agent 速查文档：[`LUNARIUM_COMMON.md`](./LUNARIUM_COMMON.md)、[`LUNARIUM_LOGGING.md`](./LUNARIUM_LOGGING.md)、[`LUNARIUM_SCHEDULER.md`](./LUNARIUM_SCHEDULER.md)。引入新依赖或写通用能力前先看这里，避免重复造轮子。

> 版本号不在本文锁定——以 `src/Directory.Packages.props` 为准。

### 3.4 遗留副本（已删除）

`src/Lunarium.Bot.Logger` 与 `src/Lunarium.Bot.Scheduler` 已在 2026-10-29 从仓库移除，由 §3.3 的 NuGet 包取代。

- 其 API 与现行 NuGet 版本**不一致**（Logger 变动最大：`Error(msg, ex)` vs `Error(ex, msg)`）
- ⚠️ `SearchBot`（Logger 29 处 + Scheduler 2 处）与 `Examples`（Logger 4 处）仍引用它们，**当前无法编译**，需先迁到 NuGet 再移除 ProjectReference

## 4. 应用项目

### 4.1 `Lunarium.Bot.Ticket`（参考实现）

工单机器人：提交入口 → 审核（可选 LLM 建议，接入 `Lunarium.Bot.AI.Interaction` 提供 `/llm配置`）→ 建频道 / 生命周期 → 归档（HTML + 附件 ZIP）→ 删除队列；支持自动通过、无人回复安抚；采用 `BotConfig<GuildConfig>` + `AiConfig` 单文件配置。

阅读顺序建议：`Program.cs` → `TicketBot.cs` → `LogConfigurator.cs` → `Model/ConfigModel.cs` → `AppInteraction/` → `TicketService/`。

### 4.2 `Lunarium.Bot.Moderation`（标准）

论坛防刷屏与反恶意顶帖风控机器人：实时监听白名单论坛消息并维护 24h 双索引滑动缓存（`DirtyDebouncer` + `DocumentStore`）与 `Lunarium.Scheduler` 定期清理/幽灵顶帖观察任务 → 规则检测 → `IAiAgentRunner` 多轮纯缓存工具预审 → 管理待审卡片 / AI 放行灰卡与人工捞回 → 管理员拍板后幂等执行提醒 / 禁言、通过 `LocalHttpClient` 调 `Archive` RPC 优先归档/锁帖、7 天清零违规账本与脱敏对外公示；另提供 `/风控`、`/维护 编辑配置` 与共享 `/llm配置` 命令组。

采用统一单文件配置基类 `BotConfig<GuildConfig>` + `AiConfig`（详见 [`src/Lunarium.Bot.Moderation/DESIGN.md`](./src/Lunarium.Bot.Moderation/DESIGN.md)）。

### 4.3 `Lunarium.Bot.Archive`（标准）

论坛 / 线程生命周期管理：按上限自动归档最不活跃帖子（仅在超限时才逐帖取最后活跃时间），每轮向运维日志频道维护一条归档报告。已全面迁移至 `BotConfig<GuildConfig>` 与 `RpcConfig.Local`（默认端口 `52002`，支持 `AuthTokenFile` / `ARCHIVE_RPC_TOKEN`）；包含优先归档（`/优先归档` 与 `PriorityArchiveService`）、置顶监控（`PinnedMonitoring`，`/维护 置顶状态` 与置顶告警交互）、临时锁帖（`/锁帖` 与 `ThreadLockService`）及内部 RPC / Proto 接口。配置走 `/维护 编辑配置` 面板，全局间隔用 `/维护 重设间隔`，立即执行用 `/维护 立即归档`。

### 4.4 `Lunarium.Bot.HealthMonitor`（标准）

宿主机与 Bot 健康监控中心：通过本机环回 HTTP（`HealthIngressServer` / `LocalHttpServer`）接收各 Bot 的注册、心跳、Job 开始/结束、Incident 与优雅停机报备；内部由 `BotRegistryService` + `HealthEvaluator`（10s 周期巡检、4 分支注册与双开 PID 检测、Monitor 重启后 `NeedReRegister` 自愈）驱动状态机，由 `HostMetrics/` 采集 CPU/MEM/SWAP/DISK/LoadAvg（`RingBuffer(60)`），并由 `Probing/SystemdProbe` 提供严格只读的 `systemctl --user` / `journalctl --user` 诊断。

- **展示板与告警分离**：`Dashboard/` 在监控面板频道维护 1 条宿主机 `Embed`（5 行摘要含磁盘进度条 + 3×3 inline 字段含 Braille 趋势图）及每个 Bot 1 条 `ComponentBuilderV2` 卡片；`Alerting/AlertNotifier` 在告警频道推送结构化运维告警与恢复通知（支持 `PrimaryMaintainerId` / `MaintainerIds` / `MaintainerRoleIds`）。
- **交互命令**：提供 `/monitor` 运维命令（刷新 / 状态 / 移除 / 静音）与 Bot 卡片按钮（`Systemd / 日志` / `Job 历史` / `移除卡片`）。详见 [`src/Lunarium.Bot.HealthMonitor/DESIGN.md`](./src/Lunarium.Bot.HealthMonitor/DESIGN.md)。

### 4.5 `Lunarium.Bot.DataCenter`（标准）

数据采集 / 分词 / PostgreSQL 持久化 / 每日活动分析机器人：已全面完成新标准迁移，采用 `BotConfig<DataCenterGuildConfig>` 单文件配置与结构化 `DatabaseConfig`（Bot Token 与 DB 密码均走独立 `0600` 密钥文件或环境变量，零明文入库）、`RuleEngine` + `BaseRuleSet` 鉴权、`MessagePrefab` / `ComponentBuilderV2` 消息与日报展示、`LogConfigurator` 审计/扫描分流，以及 `HealthMonitor` 全量托管（7 项 `LunariumScheduler` 定时任务、`每日分析` 错峰至 `06:30 Asia/Shanghai` 避让 `06:00` R2 备份，并上报 `Listener` / `DataProcess` / `UrlSignedInfoCache` / `ThreadActivityTracker` 运行期故障与恢复事件）。

### 4.6 旧架构项目

- `Lunarium.Bot.SearchBot`：搜索机器人，仍在开发，但仍是 NuGet Discord.Net 3.18.0 + 自带 `ConfigLoader` + 仓库内 Logger / Scheduler

> 原 `Lunarium.Bot.Examples` 已于 2026-10-29 移除（新项目请直接复制 `src/_template/`）。

### 4.7 冻结 / 废弃

| 项目 | 位置 | 说明 |
| --- | --- | --- |
| ReleaseBot / VoteBot / LunariumProxy | 已移出仓库（2026-10-29） | 源码可 `git checkout 97d4c89 -- <path>` 恢复；本地配置备份在 `~/Projects/Lunarium.Bot.removed/`；`LunariumProxy` 未曾入库，现位于 `~/Projects/LunariumProxy` |
| 旧 SearchBot 副本 | `LunariumBot.Net.SearchBot/` | 重组前遗留，已停止维护并移除中；现行项目是 `src/Lunarium.Bot.SearchBot` |

## 5. 新 Bot 脚手架清单

**先复制骨架** `src/_template/`（一个能 `dotnet build` 通过的最小 bot），占位符替换步骤见
[`src/_template/README.md`](./src/_template/README.md)。下面是骨架没覆盖、需要自己写的部分：

1. **csproj**（骨架已给，通常只需改项目名）
   - 首行 `<Import Project="../../build/Bot.props" />` 决定发布形态，不能删
   - `ProjectReference`：`Lunarium.Bot.Framework` + vendored Discord.Net 的 4 个项目（Core / Interactions / Rest / WebSocket）
   - `PackageReference` 不写 `Version`，由 `src/Directory.Packages.props` 统一管理；需要 LLM 时再加 `Lunarium.Bot.AI`
2. **`Program.cs`**：四段式（§2.2）
3. **`LogConfigurator.cs`**：`RootContext` + 审计前缀 + sink（§2.8）
4. **`XxxBotService.cs`**
   - 构造函数：`EnvVar token`、`ILogger`、`ProxyUrl?`
   - `ConfigurePrivateServices`：按 §2.3 的顺序注册
   - `StartAsync`：加载本地数据 → 挂事件 → `AddModulesAsync` → `LoginAsync` → `StartAsync`
   - `ReadyAsync`：首次注册命令 / 发上线通知；重连走 `Notifier.ReConnect`
   - `StopAsync`：按 §2.1 的顺序收尾
5. **配置**
   - `Model/ConfigModel.cs`：`XxxConfig : BotConfig<GuildConfig>`（自动获得 `DeployerConfig` / `HealthConfig` / `RpcConfig` / `GuildConfigs`；需要 AI 时追加 `AiConfig` 并覆写 `ValidateAdditional`）
   - `appsettings.json`（本地运行配置，不入库）+ `appsettings.template.json`（单文件模板，无需单独 `appsettings.health*.json`）
6. **交互层**
   - 命令：`InteractionModuleBase<SocketInteractionContext>`，`BeforeExecuteAsync` 里 defer
   - 鉴权：`RuleEngine` + `BaseRuleSet`（§2.5）
   - 面板 / 表单：`SessionManager` + `BaseInteractionsSession<T>`（§2.6）
   - 消息：`MessagePrefab` / `ModalWindowPrefab`（§2.7）
7. **本地数据**：运行时数据放 `storage/` 或 `data/`，确认已加入 `.gitignore`
8. **文档**：在本文件 §1.3 状态表登记；需要时补 `README` / 运维说明

**不要做的事**：手写 `DiscordSocketClient` 构造、自己写 `AuthUtils`、在业务里直接 `File.WriteAllText` 配置、复制 `Logger` / `Scheduler` 旧副本、把业务服务塞进主机容器。

## 6. 数据持久化现状

没有统一持久层，按项目选择：

- **DataCenter**：PostgreSQL + Dapper；`DBMigrations/*.pgsql` 启动时自动迁移；schema 用触发器维护一致性
- **Ticket**：本地文件（`storage/`）+ 归档 ZIP；无数据库
- **Archive**：状态报告消息 id 落 `KeyValueStore`（重启后认领并原地编辑）

新项目没有强制 ORM 要求；需要关系型数据时参考 DataCenter，简单状态优先本地文件 + `KeyValueStore` / `DocumentStore<T>`。

## 7. vendored Discord.Net

- 版本：`3.20.2`，由 `Discord.Net.Local/discordnet.version` 锁定
- **不是 submodule**：`Discord.Net/` 被 `.gitignore` 忽略，对 git 只是一个普通目录
- 维护脚本：`Discord.Net.Local/sync-discordnet.sh`（按 tag 克隆 / 切换官方仓库，再注入 `Directory.Build.props`）
- `Directory.Build.props` 做两件事：`InternalsVisibleTo → Lunarium.Bot.Framework`、关闭强签名
- 全新 clone 后**必须**先跑一次同步脚本，否则项目无法编译；升级版本改 `discordnet.version` 后重跑
- 标准项目通过 `ProjectReference` 引用 `Discord.Net/src/*`，不走 NuGet；`SearchBot` / `Examples` 仍是 NuGet 3.18.0（见 §4.6）

## 8. 当前状态与已知不一致

> 快照：2026-12-26。架构信息以本文为准，功能进度以 `git log` 为准。

- Framework 完成公共配置基类（`BotConfig<T>` / `DeployerConfig` / `HealthConfig` / `RpcConfig` / `SecretFileReader`）、本机 HTTP RPC、`HealthReporter` / `HealthFallbackSink` 健康上报与 `Notifications/` 统一运维告警回退发送器；AI 完成 `IAiAgentRunner` 与 `AiConfig` 热更新扩展；`AI.Interaction` 抽离通用 `/llm配置` 交互桥接层
- `Lunarium.Bot.HealthMonitor` 完成宿主机监控、只读 systemd 诊断、展示板与告警中心并上线；`Archive`、`Ticket`、`Moderation`、`DataCenter` 均已完成 Job / Incident / 优雅停机接入并部署至生产（`Moderation` 与 `DataCenter` 直接复用 `LunariumScheduler` 健康接入）
- Ticket、Archive、Moderation、HealthMonitor、DataCenter 与 `_template` 均已统一至单文件 `BotConfig<T>`（Ticket / Moderation 接入 `/llm配置`，Archive RPC 接入 `RpcConfig.Local`，DataCenter 使用结构化 `DatabaseConfig` 外置 DB 密码）
- SearchBot 仍为旧架构（引用已删除的仓库内 Logger / Scheduler，当前无法编译）；Examples 已移除

已知待收敛项：

1. `tests/Lunarium.Bot.Framework.Tests`、`tests/Lunarium.Bot.AI.Tests`、`tests/Lunarium.Bot.AI.Interaction.Tests`、`tests/Lunarium.Bot.Proto.Tests`、`tests/Lunarium.Bot.HealthMonitor.Tests`、`tests/Lunarium.Bot.Archive.Tests`、`tests/Lunarium.Bot.Ticket.Tests`、`tests/Lunarium.Bot.Moderation.Tests`、`tests/Lunarium.Bot.DataCenter.Tests` 及 `tests/Lunarium.Bot.Archive.E2ETests` 已覆盖核心共享库、健康监控与四大标准 Bot 模块；其余项目与真实 Discord E2E 待补

## 9. 参考资料

- [`LUNARIUM_COMMON.md`](./LUNARIUM_COMMON.md)：`Lunarium.Common` 模块速查、选型与本仓库用法
- [`LUNARIUM_LOGGING.md`](./LUNARIUM_LOGGING.md)：日志上下文、过滤前缀、初始化顺序、审计分层与可选子包
- [`LUNARIUM_SCHEDULER.md`](./LUNARIUM_SCHEDULER.md)：`Lunarium.Scheduler` 用法、私有容器接入与 Cron / 互斥组
- [`build-deploy-tools/local-deploy/README.md`](./build-deploy-tools/local-deploy/README.md)：本地测试部署工具 `ldeploy`（CLI + Textual TUI，不使用 systemd，测试目录默认 `tests/local-deploy/`）
- [`deploy.md`](./deploy.md)：远端生产部署手册（SSH + rsync + 用户级 systemd）
- [`Discord.Net.Local/Directory.Build.props`](./Discord.Net.Local/Directory.Build.props)：vendored Discord.Net 的注入配置
- 外部库源码：`~/Projects/Lunarium.Common`、`~/Projects/Lunarium.Logging`、`~/Projects/Lunarium.Scheduler`
