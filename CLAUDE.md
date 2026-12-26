# CLAUDE.md/AGENTS.md — Agent 速查

> 架构、项目状态、新 Bot 脚手架一律以 [`README.md`](./README.md) 为准。
> 本文件只记录 agent 最容易踩的坑，不重复架构说明。

## 硬约束

- **新代码 / 重构照 `src/Lunarium.Bot.Ticket`**；共享设施只加到 `Lunarium.Bot.Framework` / `Lunarium.Bot.AI` / `Lunarium.Bot.AI.Interaction`。
- **不要引用已删除的工程**：`Lunarium.Bot.Extensions`、`Lunarium.Bot.Logger`、`Lunarium.Bot.Scheduler`（2026-10-29 删除，统一用 NuGet `Lunarium.Logging` / `Lunarium.Scheduler`）；`SearchBot` 仍引用后两者，**当前无法编译**。
- **不要引用已移出仓库的项目**：`ReleaseBot`、`VoteBot`、`LunariumProxy`、`Examples`（2026-10-29 移出，前三个见提交 `97d4c89`，Examples 见 `3ea8a1d`）；也不要参考 `SearchBot` 的架构。
- **配置文件**：`appsettings.json` 是本地运行配置，**不入库**；只提交 `appsettings.template.json`。标准 Bot（`Ticket` / `Archive` / `Moderation` / `HealthMonitor` / `DataCenter` / `_template`）通过 `BotConfig<T>` 将 `DeployerConfig` / `HealthConfig` / `RpcConfig` 合并至单文件 `appsettings.json`。密钥只走独立密钥文件（`BotTokenFile` / `ApiKeyFile` / `AuthTokenFile` / `PasswordFile`）、环境变量或运行期内存，不进配置文件。
- **配置写回**只能走 `ConfigLoader<T>.TryUpdate`；不要直接改 `.Value` 上的属性。
- **鉴权**用 `RuleEngine` + `BaseRuleSet`；不要新写 `AuthUtils`。
- **消息**用 `MessagePrefab` / `ModalWindowPrefab`；不要新写 `EmbedBuilder` 拼装。

## 常用命令

```bash
# 构建（Ticket / Archive / Moderation / HealthMonitor / DataCenter 均已统一到 BotConfig<T> 单文件配置基类）
dotnet build src/Lunarium.Bot.Ticket/Lunarium.Bot.Ticket.csproj
dotnet build src/Lunarium.Bot.Archive/Lunarium.Bot.Archive.csproj
dotnet build src/Lunarium.Bot.Moderation/Lunarium.Bot.Moderation.csproj
dotnet build src/Lunarium.Bot.HealthMonitor/Lunarium.Bot.HealthMonitor.csproj
dotnet build src/Lunarium.Bot.DataCenter/Lunarium.Bot.DataCenter.csproj

# 构建共享库
dotnet build src/Lunarium.Bot.Proto/Lunarium.Bot.Proto.csproj
dotnet build src/Lunarium.Bot.Framework/Lunarium.Bot.Framework.csproj
dotnet build src/Lunarium.Bot.AI/Lunarium.Bot.AI.csproj
dotnet build src/Lunarium.Bot.AI.Interaction/Lunarium.Bot.AI.Interaction.csproj

# 测试：dotnet test tests/Lunarium.Bot.Framework.Tests/Lunarium.Bot.Framework.Tests.csproj
#       dotnet test tests/Lunarium.Bot.AI.Tests/Lunarium.Bot.AI.Tests.csproj
#       dotnet test tests/Lunarium.Bot.AI.Interaction.Tests/Lunarium.Bot.AI.Interaction.Tests.csproj
#       dotnet test tests/Lunarium.Bot.Proto.Tests/Lunarium.Bot.Proto.Tests.csproj
#       dotnet test tests/Lunarium.Bot.HealthMonitor.Tests/Lunarium.Bot.HealthMonitor.Tests.csproj
#       dotnet test tests/Lunarium.Bot.Archive.Tests/Lunarium.Bot.Archive.Tests.csproj
#       dotnet test tests/Lunarium.Bot.Ticket.Tests/Lunarium.Bot.Ticket.Tests.csproj
#       dotnet test tests/Lunarium.Bot.Moderation.Tests/Lunarium.Bot.Moderation.Tests.csproj
#       dotnet test tests/Lunarium.Bot.DataCenter.Tests/Lunarium.Bot.DataCenter.Tests.csproj
#       dotnet test tests/Lunarium.Bot.Archive.E2ETests/Lunarium.Bot.Archive.E2ETests.csproj  # 真实测试服，需本地 env

# 本地运行（CWD 必须是项目目录，配置按 CWD → 程序目录查找）
cd src/Lunarium.Bot.Ticket
TICKET_BOT_TOKEN=... dotnet run
```

- 全解决方案构建可能因旧架构项目失败（当前是 SearchBot，引用已删除的旧 Logger / Scheduler），属预期；判断改动是否引入回归时以相关项目为准。
- vendored Discord.Net 缺失时先跑 `Discord.Net.Local/sync-discordnet.sh`。

## 改完自查

1. 是否只引用了 `Framework` / NuGet `Common` / `Logging`，没有碰遗留副本？
2. 配置模型是否实现了 `IValidatableObject`，错误文案是否可回显？
3. 新增交互是否走了 `RuleEngine`，失败是否 `ephemeral` 回复？
4. 日志上下文是否带 `RootContext` 前缀，审计事件是否进了 `Audit` sink？
5. `Program.cs` 是否仍然只有四段职责？

## 参考资料

- [`README.md`](./README.md)：架构标准、项目状态、脚手架清单
- [`project_style.md`](./project_style.md)：代码规范与已验证经验（含"禁止 `.ConfigureAwait(false)`"等硬规则）
- [`coding-style.md`](./coding-style.md)：dotnet/runtime C# Coding Style 的本地副本；本仓未覆盖的 C# 风格以此为准（差异清单见 `project_style.md` §0）
- [`LUNARIUM_COMMON.md`](./LUNARIUM_COMMON.md)：`Lunarium.Common` 模块速查、选型、本仓库用法与坑
- [`LUNARIUM_LOGGING.md`](./LUNARIUM_LOGGING.md)：`Lunarium.Logging` 初始化顺序、上下文与过滤前缀的坑、可选子包用法
- [`LUNARIUM_SCHEDULER.md`](./LUNARIUM_SCHEDULER.md)：`Lunarium.Scheduler` 用法、私有容器接入、Cron / 互斥组与坑
- [`deploy.md`](./deploy.md)：远端部署手册（**被要求"部署到服务器"时先读这份**，含 bash 与 CLI 两条等价路径、判定标准、禁令与回滚）
