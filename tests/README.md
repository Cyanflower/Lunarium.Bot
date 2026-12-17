# tests/

测试目录分三块：

| 目录 | 用途 |
| --- | --- |
| `Lunarium.Bot.Framework.Tests/` | xunit 单元测试 + L1a 边界集成测试（文件、环回 HTTP、JSON） |
| `Lunarium.Bot.Proto.Tests/` | Archive 内部 RPC 协议的 JSON 往返与路由常量 |
| `Lunarium.Bot.Archive.Tests/` | Archive L1a：RPC 错误码/幂等、锁帖与优先归档持久化 |
| `Lunarium.Bot.Archive.E2ETests/` | C# E2E：本地启动 Archive、真实测试服 Discord.Net REST 操作与 RPC 断言 |
| `agent/` | 真实 Discord 测试服的辅助工具（待迁移/废弃） |
| `environment/` | E2E 环境夹具：测试服 ID、各 bot 的本地环境变量模板 |

## 运行

```bash
dotnet test tests/Lunarium.Bot.Framework.Tests/Lunarium.Bot.Framework.Tests.csproj
dotnet test tests/Lunarium.Bot.Proto.Tests/Lunarium.Bot.Proto.Tests.csproj
dotnet test tests/Lunarium.Bot.Archive.Tests/Lunarium.Bot.Archive.Tests.csproj
```

E2E（真实测试服，需要本地 env，不在 CI 默认执行）：

```bash
dotnet test tests/Lunarium.Bot.Archive.E2ETests/Lunarium.Bot.Archive.E2ETests.csproj
```

E2E 会读取 `tests/agent/.env`、`tests/environment/guild.env`、`tests/environment/bot-env-config/archive.env`（进程环境变量优先），在 `AGENT_SANDBOX_CATEGORY_ID` 下创建临时 forum/staff 频道，测试结束自动清理。需要先构建 Archive（E2E 项目已通过 `ReferenceOutputAssembly=false` 依赖构建）。

覆盖率（只统计被测仓库代码，排除 Discord.Net / xunit 等依赖）：

```bash
dotnet test tests/Lunarium.Bot.Framework.Tests/Lunarium.Bot.Framework.Tests.csproj \
  --collect:"XPlat Code Coverage" --settings tests/coverage.runsettings
```

不要用 `dotnet test Lunarium.Bot.slnx`：解决方案里仍有无法编译的旧项目。

测试项目的包版本由 `Directory.Packages.props` 单独维护；不要往 `src/Directory.Packages.props` 里加测试包。

## 约定

- 单元测试不依赖真实 Discord、不依赖网络。
- L1a 集成测试可以用临时目录和本机环回端口，但 Discord 必须被替换或不在调用路径上。
- 真实 Discord 场景放 `Lunarium.Bot.Archive.E2ETests/`（C#），默认不跑；`agent/` 仅保留作辅助工具，后续迁移后删除。
- 测试代码同样禁止 `.ConfigureAwait(false)`。
