# Lunarium Local Deploy（`ldeploy`）

面向**新标准 Bot** 的本地测试部署工具，同时提供：

- **纯 CLI**：核心逻辑零第三方依赖，适合脚本化调用；
- **交互式 TUI**：Python + Textual，视觉与交互参考 `../Lunarium.Servo`。

它把「构建产物 + 配置 JSON + 共享密钥 + 权限 + 本地进程管理」收敛到一个自包含的测试目录中，**完全不使用 systemd**，也**不会改动生产部署工具 `build-deploy-tools/deploy.py`**。

---

## 1. 定位与边界

### 1.1 支持范围

只支持符合新标准架构的 Bot：

- 根配置继承 `BotConfig<T>`；
- 单文件配置 `appsettings.json`，模板为 `appsettings.template.json`；
- 模板包含标准节：`DeployerConfig`、`HealthConfig`、`RpcConfig`、`GuildConfigs`；
- Bot Token / API Key / RPC Token 通过配置文件里的独立路径字段（`BotTokenFile` / `ApiKeyFile` / `AuthTokenFile`）引用。

当前仓库自动识别到的标准项目：`Ticket`、`Archive`、`Moderation`、`Lum`。后续新增的标准 Bot 只要满足上面条件就会自动出现在项目列表中，无需修改工具。

### 1.2 明确不做的内容

- **不适配旧架构 Bot**：`DataCenter`、`HealthMonitor`、`Summary`、`SearchBot` 等不会出现在部署列表中，也不处理 `.jsonc`、独立 `appsettings.health.json`、环境变量 Token 文件等旧约定。
- **不管理 systemd**：不生成 unit 文件，不调用 `systemctl` / `journalctl`，进程由工具直接启动和停止。
- **不是生产部署工具**：不涉及 SSH、rsync、远端备份或生产目录；生产部署仍使用 `build-deploy-tools/deploy.py` 与 `deploy.md`。

---

## 2. 快速开始

```bash
cd build-deploy-tools/local-deploy
uv sync --group dev --extra tui
```

> `textual` 是可选依赖：只使用 CLI 时不需要 TUI 依赖；启动 TUI 前需执行带 `--extra tui` 的同步命令。

### 2.1 启动 TUI

```bash
uv run ldeploy
# 或显式指定
uv run ldeploy tui
```

### 2.2 纯 CLI 示例

```bash
# 列出标准 Bot 与部署状态
uv run ldeploy list

# 构建并部署 Ticket 到默认测试目录 tests/local-deploy/Ticket
uv run ldeploy deploy Ticket

# 写入 Bot Token（从标准输入读取，避免留在 shell 历史里）
printf '%s\n' "$TEST_TICKET_BOT_TOKEN" \
  | uv run ldeploy secrets set Ticket TICKET_BOT_TOKEN --stdin

# 启动 / 查看日志 / 停止
uv run ldeploy start Ticket
uv run ldeploy logs Ticket --lines 120
uv run ldeploy logs Ticket --source runtime --follow
uv run ldeploy stop Ticket
```

也可以从仓库根目录调用：

```bash
uv run --project build-deploy-tools/local-deploy ldeploy deploy Ticket
```

---

## 3. 默认目录布局与权限

默认测试根目录为仓库下的 `tests/local-deploy/`（已加入根 `.gitignore`；不要提交测试密钥或测试运行时数据）。多项目共享同一个 `.secrets/` 目录。

```text
tests/local-deploy/
├── .secrets/                       # 0700，共享密钥目录
│   ├── TICKET_BOT_TOKEN            # 0600
│   ├── DEEPSEEK_API_KEY            # 0600（Ticket / Moderation 共享）
│   ├── ARCHIVE_BOT_TOKEN           # 0600
│   ├── ARCHIVE_RPC_AUTHTOKEN       # 0600（Archive 本地 RPC 与 Moderation 远端共享）
│   ├── MODERATION_BOT_TOKEN        # 0600
│   └── MODERATION_RPC_AUTHTOKEN    # 0600
└── Ticket/
    ├── Lunarium.Bot.Ticket         # 0755，单文件二进制
    ├── appsettings.json            # 0600，测试配置
    ├── .bundle/                    # 0700，单文件解压目录
    ├── .ldeploy/                   # 0700，工具状态目录
    │   ├── deploy.json             # 0600，最近一次部署元数据
    │   └── state.json              # 0600，运行中进程状态（存在时）
    ├── Logs/
    │   ├── console.log             # 进程 stdout/stderr（工具追加）
    │   └── Runtime/Runtime.log     # 程序自身日志 sink 生成
    ├── KeyValueStore/              # 运行时生成
    ├── DocumentStore/              # 运行时生成
    └── storage/                    # 运行时数据目录（Ticket / Moderation 等）
```

| 路径 | 权限 | 说明 |
|---|---|---|
| 测试根目录、项目目录 | `0755` | 创建时显式设置 |
| `<Project>/<Assembly>` | `0755` | 唯一可执行产物 |
| 其他发布资源文件 / 目录 | `0644` / `0755` | 如未来标准 Bot 带资源目录 |
| `<Project>/appsettings.json` | `0600` | 原子写入 |
| `<root>/.secrets/` | `0700` | 每次部署都会收紧 |
| 密钥文件 | `0600` | 已存在也收紧权限，但不覆盖内容 |
| `<Project>/.bundle/`、`.ldeploy/` | `0700` | 解压目录与状态目录 |
| `<Project>/Logs/`、`storage/` | `0755` | 运行时目录 |

说明：

- `--root <dir>` 可替换默认测试根目录；`--dest <dir>` 可单独指定某个项目的测试目录。
- 使用 `--dest` 时，配置中的密钥路径仍然指向 `--root` 下的共享 `.secrets/`（默认 `tests/local-deploy/.secrets/`），以保证跨项目共享 Token。
- 所有配置、密钥、二进制更新均通过「同目录临时文件 + `os.replace`」原子替换，避免写一半或运行时覆写二进制。

---

## 4. 部署流程详解

一次 `deploy` 的完整过程：

1. **检查运行状态**  
   如果目标项目正在运行，默认拒绝部署；必须显式选择 `--stop-running`（停掉后部署，保持停止）或 `--restart-running`（停止 → 部署 → 重新启动）。TUI 中在确认弹窗确认后会按「停止 → 部署 → 重启」执行。两者同时传入会报错。
2. **构建**  
   执行：

   ```bash
   dotnet publish <csproj> -c Release -o <staging>/<Project> --nologo
   ```

   暂存目录默认是 `build-deploy-tools/local-deploy/.staging/<Project>`（已忽略，不入库）。  
   `--configuration` 可改 `dotnet` 配置（默认 `Release`）。  
   `--no-build` 复用已有暂存目录，不做构建；若暂存目录不存在或找不到唯一可执行文件会失败。
3. **清理与识别产物**  
   删除暂存目录中的本地真实配置（`appsettings.json`、`appsettings.jsonc`、`appsettings.health.json`），然后要求目录中存在且仅存在一个可执行文件（排除 `.json/.jsonc/.sh/.dll/.pdb/.so`）。
4. **复制到测试目录**  
   复制二进制与必要资源（跳过 `appsettings*.json` / `appsettings*.jsonc`，因此模板不会被复制到测试目录）。二进制 `0755`，其他文件 `0644`。测试目录中的 `appsettings.json`、`Logs/`、`storage/`、`.bundle/` 等不会被清空或删除。
5. **生成/校正配置**  
   - 首次部署：读取 `<project>/appsettings.template.json`，生成 `<dest>/appsettings.json`（`0600`）。
   - 再次部署：默认读取并保留已有 `<dest>/appsettings.json` 的全部业务配置，仅重新校正密钥路径字段。
   - `--reset-config`（TUI 为 `D`）：忽略已有配置，从模板重建。适用于模板 schema 变更、配置被改坏或想恢复默认测试值。
   - 已有配置 JSON 语法错误时部署失败并提示使用 `--reset-config`，不会静默覆盖。
6. **创建密钥文件**  
   按配置中出现的密钥路径字段，创建共享 `.secrets` 目录和对应文件并设置权限（详见下一节）。
7. **写入部署元数据**  
   在 `.ldeploy/deploy.json` 记录部署时间、Git 短提交号（项目目录有未提交/未忽略改动时追加 `-dirty`）、二进制名、大小、SHA-256、配置文件名与密钥字段列表。
8. **输出摘要并完成**  
   若选择了 `--restart-running`，此时重新启动进程。`--dry-run` 会打印计划（目标目录、构建命令、配置策略、将创建/保留的密钥）但不产生任何副作用。

### 4.1 配置文件密钥路径改写

递归扫描配置 JSON 中所有值为字符串的以下字段（包括空字符串）：

- `BotTokenFile`
- `ApiKeyFile`
- `AuthTokenFile`

不管模板或旧配置里原本写的是 `/home/xxxx/.secret/...`、空字符串还是其他路径，都会按**当前配置上下文**改写为 `<root>/.secrets/<固定文件名>` 的绝对路径。固定文件名的推导规则：

| 字段 | 上下文 | 固定文件名 |
|---|---|---|
| `BotTokenFile` | 同级 `BotTokenEnvVar` 非空 | 该环境变量名（如 `TICKET_BOT_TOKEN`） |
| `BotTokenFile` | 否则 | `<PROJECT>_BOT_TOKEN` |
| `ApiKeyFile` | 同级 `ApiKeyEnvironmentVariable` 非空 | 该环境变量名（如 `DEEPSEEK_API_KEY`） |
| `ApiKeyFile` | 否则 | `DEEPSEEK_API_KEY` |
| `AuthTokenFile` | 位于 `RpcConfig.Remote.<Service>` 下 | `<SERVICE>_RPC_AUTHTOKEN`（如 `ARCHIVE_RPC_AUTHTOKEN`） |
| `AuthTokenFile` | 其他位置（如 `RpcConfig.Local`） | `<PROJECT>_RPC_AUTHTOKEN` |

`<PROJECT>` 为项目短名转大写（非字母数字替换为 `_`）。当前项目实际生成示例：

| 项目 | 字段 | 测试目录中的值 |
|---|---|---|
| Ticket | `DeployerConfig.BotTokenFile` | `<root>/.secrets/TICKET_BOT_TOKEN` |
| Ticket | `AiConfig.ApiKeyFile` | `<root>/.secrets/DEEPSEEK_API_KEY` |
| Archive | `DeployerConfig.BotTokenFile` | `<root>/.secrets/ARCHIVE_BOT_TOKEN` |
| Archive | `RpcConfig.Local.AuthTokenFile` | `<root>/.secrets/ARCHIVE_RPC_AUTHTOKEN` |
| Moderation | `DeployerConfig.BotTokenFile` | `<root>/.secrets/MODERATION_BOT_TOKEN` |
| Moderation | `AiConfig.ApiKeyFile` | `<root>/.secrets/DEEPSEEK_API_KEY` |
| Moderation | `RpcConfig.Local.AuthTokenFile` | `<root>/.secrets/MODERATION_RPC_AUTHTOKEN` |
| Moderation | `RpcConfig.Remote.Archive.AuthTokenFile` | `<root>/.secrets/ARCHIVE_RPC_AUTHTOKEN` |
| Lum | `DeployerConfig.BotTokenFile` | `<root>/.secrets/LUM_BOT_TOKEN` |

这样既保证路径**固定可预测**，也使 Archive 与 Moderation 共享同一个 `ARCHIVE_RPC_AUTHTOKEN` 文件，方便联调本机 RPC。

### 4.2 项目发现规则

工具扫描 `<repo>/src/*/*.csproj`，同时满足以下条件才纳入：

1. 项目目录名不以 `_` 开头；
2. `.csproj` 中引用 `build/Bot.props`；
3. 项目目录下存在 `appsettings.template.json`，可解析为 JSON object，且包含 `DeployerConfig`、`HealthConfig`、`RpcConfig`、`GuildConfigs` 四个标准节。

项目名查找大小写不敏感，可用短名（`Ticket`）、目录名（`Lunarium.Bot.Ticket`）或程序集名。

---

## 5. 密钥管理

### 5.1 创建与保留策略

| 情况 | 行为 |
|---|---|
| 文件不存在，且字段类型为 Bot Token / API Key | 创建**空**的 `0600` 占位文件，等待用户填写 |
| 文件不存在，且字段为 `AuthTokenFile`（RPC） | 自动生成 `Lunarium.RPC.<32 位字母数字随机串>` 并写入 `0600` 文件 |
| 文件已存在，内容非空 | **绝不覆盖内容**，只把权限收紧为 `0600` |
| 文件已存在但为空的 RPC Token 文件 | 自动补生成 RPC token（视为未初始化） |
| 目录不存在 | 创建 `0700` 的父目录 |

- 密钥从不写入 `appsettings.json`，配置里只有**绝对路径**。
- `.secrets/` 跨项目共享：
  - Ticket 与 Moderation 共用 `DEEPSEEK_API_KEY`；
  - Archive 的 `RpcConfig.Local.AuthTokenFile` 与 Moderation 的 `RpcConfig.Remote.Archive.AuthTokenFile` 共用 `ARCHIVE_RPC_AUTHTOKEN`。
- 部署时不会清除或搬走已有密钥；`--reset-config` 只重建配置，也不删除密钥文件。

### 5.2 写入密钥

CLI：

```bash
# 从标准输入读取（推荐，避免 shell 历史与进程参数泄露）
printf '%s\n' "$VALUE" | uv run ldeploy secrets set Ticket TICKET_BOT_TOKEN --stdin

# 交互式隐藏输入（stdin 是 tty 且未给 --stdin）
uv run ldeploy secrets set Ticket DEEPSEEK_API_KEY

# 查看密钥状态（只显示路径、权限、是否已填写，不显示内容）
uv run ldeploy secrets Ticket
```

`<NAME>` 可以用密钥文件名（`TICKET_BOT_TOKEN`）、完整字段路径（`DeployerConfig.BotTokenFile`）或字段叶子名（`BotTokenFile`）。

校验规则（与 `SecretFileReader` 对齐）：

- 自动 Trim 首尾空白；
- 拒绝空内容和包含换行的值；
- 限制 ≤ 4096 字节；
- 原子覆写并设置 `0600`；
- 输出与日志绝不打印密钥原文。

TUI 中按 `e` 打开密钥弹窗：名称可编辑，默认填充当前缺失的第一项；值输入框为密码模式不回显。保存后立即写入对应 `0600` 文件并刷新状态。

### 5.3 安全建议

- 本地测试请使用**独立的测试 Bot Token / API Key**，不要把生产 Token 直接复制进测试目录。
- `tests/local-deploy/` 已在 `.gitignore` 中；不要强制 `git add` 其中的配置、日志或 `.secrets`。
- 空占位文件不会包含任何伪造凭据；程序启动时 `SecretFileReader` 会将其视为不可用。

---

## 6. 进程管理（不使用 systemd）

### 6.1 启动

`ldeploy start <Project>` / TUI `s`：

- 以 `<dest>/<Assembly>` 启动，`cwd = <dest>`，使程序按「当前目录 → 程序目录」都能正确读取测试目录里的 `appsettings.json`，日志与相对路径数据也落在测试目录内。
- 显式设置 `DOTNET_BUNDLE_EXTRACT_BASE_DIR=<dest>/.bundle`，避免单文件解压到 `~/.net` 等测试目录外。
- 继承当前环境变量（包括代理等），并仅额外设置上述变量。
- 使用 `start_new_session=True` 启动为独立进程组；CLI/TUI 退出后进程继续运行。
- stdout/stderr 以追加模式写入 `<dest>/Logs/console.log`。
- 启动后等待约 0.5 秒确认进程仍存活；若立即退出，错误信息包含退出码和最近日志末尾，且清理状态文件。

### 6.2 状态与 PID 校验

- 运行状态保存在 `<dest>/.ldeploy/state.json`（`0600`），记录 `pid`、`proc_start_ticks`、`started_at`、`binary`、`console_log`。
- 读取状态时同时校验：
  1. `/proc/<pid>/stat` 存在且进程状态不是僵尸/死亡；
  2. 当前 `starttime` 与保存的 `proc_start_ticks` 一致。  
  若进程已退出或 PID 被复用，会清理过期状态并视为未运行。
- `deploy.json` 保存最近部署元数据，供 `status`、TUI Info 视图展示。

### 6.3 停止与重启

- `stop`：向进程组发送 `SIGTERM`，默认等待 30 秒（`--timeout` 可调）；超时仍存活则发送 `SIGKILL`，最后清理状态文件。
- 暂停运行的进程不存在时返回成功，并提示「未在运行」。
- `restart`：先执行停止，再启动；未部署会报错。
- 进程托管期间不会自动拉起或监控崩溃重启（没有 systemd/supervisor 语义）。

### 6.4 日志

| 日志 | 路径 | 来源 |
|---|---|---|
| `console`（默认） | `<dest>/Logs/console.log` | 工具捕获的进程 stdout/stderr（追加） |
| `runtime` | `<dest>/Logs/Runtime/Runtime.log` | Bot 自身 `LogConfigurator` 的运行时日志 sink |

```bash
uv run ldeploy logs Ticket --lines 200
uv run ldeploy logs Ticket --source runtime --lines 200
uv run ldeploy logs Ticket --follow          # 先打印末尾，再持续跟踪新内容
```

`--follow` 按字节偏移持续追加；检测到日志被截断/轮转时会重置偏移。

---

## 7. CLI 参考

### 7.1 全局选项

| 选项 | 说明 | 默认值 |
|---|---|---|
| `--repo PATH` | 仓库根目录 | 自动向上查找含 `src/Directory.Packages.props` 与 `Lunarium.Bot.slnx` 的目录（或环境变量 `LUNARIUM_REPO_ROOT`） |
| `--root PATH` | 测试部署根目录 | `<repo>/tests/local-deploy` |
| `--staging-root PATH` | 构建暂存根目录 | `<repo>/build-deploy-tools/local-deploy/.staging` |
| `-V, --version` | 显示版本 | — |

全局选项可放在子命令前，也可放在子命令后。`--dest` 仅出现在具体子命令中。

### 7.2 命令列表

| 命令 | 说明 |
|---|---|
| `ldeploy` / `ldeploy tui` | 启动 Textual TUI |
| `ldeploy list` | 列出所有标准 Bot 的状态、PID、缺失密钥数量、测试目录 |
| `ldeploy deploy <Project>` | 构建并部署到测试目录（详见下文选项） |
| `ldeploy status [Project]` | 查看单个项目详情；省略项目时输出全部项目 |
| `ldeploy start <Project>` | 启动本地测试进程，输出 PID |
| `ldeploy stop <Project>` | 停止本地测试进程 |
| `ldeploy restart <Project>` | 停止并重新启动 |
| `ldeploy logs <Project>` | 查看日志，支持 `--source`、`--lines`、`-f/--follow` |
| `ldeploy secrets <Project>` | 查看密钥路径、权限、是否已填写 |
| `ldeploy secrets set <Project> <NAME> [--stdin]` | 写入密钥值（tty 下隐藏输入；`--stdin` 从标准输入读取全部内容） |
| `ldeploy config <Project>` | 打印生成的 `appsettings.json` 路径 |

### 7.3 `deploy` 选项

| 选项 | 说明 |
|---|---|
| `--no-build` | 复用已有暂存构建，不调用 `dotnet publish` |
| `--reset-config` | 从模板重建 `appsettings.json`（覆盖测试目录现有配置） |
| `--stop-running` | 若进程正在运行，先停止再部署，部署后保持停止 |
| `--restart-running` | 若进程正在运行，停止 → 部署 → 重新启动 |
| `--configuration NAME` | 传给 `dotnet publish -c`，默认 `Release` |
| `--dry-run` | 只打印计划，不写文件、不构建、不改变进程 |
| `--dest PATH` | 指定本项目的测试目录，覆盖默认 `<root>/<Project>` |

`--stop-running` 与 `--restart-running` 互斥。

### 7.4 通用选项

- `--dest PATH`：`deploy` / `status` / `start` / `stop` / `restart` / `logs` / `secrets` / `config` 都支持，用于定位非默认测试目录。
- `--lines N`：`logs` 默认 200。
- `--source console|runtime`：`logs` 默认 `console`。
- `--timeout SEC`：`stop` / `restart` 默认 30 秒。

### 7.5 退出码

| 退出码 | 含义 |
|---|---|
| `0` | 成功 / 用户中断（Ctrl+C） |
| `2` | 参数错误、找不到仓库/项目、缺少 TUI 依赖等使用错误 |
| `3` | 构建、部署、密钥写入、进程启停等操作失败 |

### 7.6 状态判定

- **未部署**：测试目录中缺少二进制或 `appsettings.json`。
- **已停止**：二进制与配置均存在，且无有效运行进程。
- **运行中**：`.ldeploy/state.json` 对应进程存活且启动时刻匹配。
- **缺失密钥**：只统计非 RPC 的空占位密钥（Bot Token / API Key）；RPC token 由工具自动生成，不计入缺失。

---

## 8. TUI 使用说明

### 8.1 界面布局

```text
┌ 顶部栏：Lunarium Local Deploy · root 路径 · 运行中/已部署/总数 ┐
├──────────────────┬───────────────────────────────────────────────┤
│ Projects         │ Project 状态卡：项目名、目录、状态、PID、密钥  │
│  / 筛选输入框    │ 行内操作：[d Deploy] [s Start] [x Stop] [r Restart]
│  ▸ Ticket ●      │ 视图标签：[1 Logs] [2 Info] [3 Config] [4 Secrets]
│    Archive ○     │                                               │
│    Moderation !  │ 当前视图内容：                                 │
│    Lum ·         │  Logs / Info / Config / Secrets               │
├──────────────────┴───────────────────────────────────────────────┤
│ ↑↓ 切换  d 部署  s 启动  x 停止  r 重启  e 密钥  / 搜索  l 日志源  ? 帮助  q 退出 │
└──────────────────────────────────────────────────────────────────┘
```

- 宽屏（≥110 列）左右双栏；较窄（80–109 列）上下布局；极窄（<80 列）紧凑模式压缩项目列表列。
- 启动时默认优先选中第一个**已部署**项目；没有已部署项目时选中第一个项目。
- 状态每 1 秒刷新；日志自动读取末尾 300 行；配置/Info/Secrets 随选中项目和部署结果更新。
- 项目图标：`●` 运行中、`○` 已部署停止、`!`/`⚠` 缺少 Bot Token 或 API Key、`·` 未部署。

### 8.2 快捷键

| 按键 | 功能 |
|---|---|
| `j` / `k` 或 `↑` / `↓` | 切换项目 / 滚动内容 |
| `/` | 聚焦项目筛选框（回车回到列表） |
| `Tab` / `Shift+Tab` | 焦点切换 |
| `1` / `2` / `3` / `4` | 切换视图：Logs / Info / Config / Secrets |
| `d` | 部署到测试目录（保留已有配置，仅校正密钥路径） |
| `D` | 从模板重建配置并部署（需确认，覆盖现有 `appsettings.json`） |
| `s` / `x` / `r` | 启动 / 停止 / 重启本地测试进程 |
| `e` | 打开密钥弹窗（名称 + 密码输入框，不回显） |
| `l` | 切换日志源 `console` ↔ `runtime` |
| `?` | 打开帮助弹窗 |
| `q` | 退出 TUI（**不会**停止已启动的测试进程） |

点击状态卡上的 `Deploy / Start / Stop / Restart` 芯片和视图标签与快捷键等价；底部快捷键条也可点击。

### 8.3 弹窗

- **部署确认**：显示项目、测试目录、当前是否运行（运行中会说明将停止并部署后重启）、配置策略（保留/重建）、共享密钥目录。`y` / 回车 / 「确认执行」确认；`Esc` / `n` / 「取消」取消。
- **重建配置确认**：`D` 触发，标题为「重建配置并部署」，提示现有测试配置会被覆盖。
- **密钥弹窗**：名称输入框默认为缺失的第一项（全部已填写时为第一项）；值输入框为密码模式；`Enter` 在名称框跳到值框，在值框保存；`Esc` 取消。
- **帮助弹窗**：`?` 打开，`Esc` / `q` / `?` 关闭。

---

## 9. 典型工作流

### 9.1 首次部署并启动单个 Bot

```bash
cd build-deploy-tools/local-deploy
uv sync --group dev --extra tui

uv run ldeploy deploy Ticket

# 填写 Token（以及需要 LLM 时的 API Key）
printf '%s\n' "$TEST_TICKET_BOT_TOKEN" | uv run ldeploy secrets set Ticket TICKET_BOT_TOKEN --stdin
printf '%s\n' "$TEST_DEEPSEEK_API_KEY"   | uv run ldeploy secrets set Ticket DEEPSEEK_API_KEY --stdin

uv run ldeploy start Ticket
uv run ldeploy logs Ticket --follow
# 另开终端或 Ctrl+C 后
uv run ldeploy stop Ticket
```

> 仓库里的 `appsettings.template.json` 中 `GuildConfigs` / 频道 ID 多为示例或生产 ID；本地测试前请编辑 `tests/local-deploy/Ticket/appsettings.json` 为测试服务器配置。后续部署默认会保留这些修改。

### 9.2 Archive + Moderation 本机 RPC 联调

1. 分别部署两个项目：

   ```bash
   uv run ldeploy deploy Archive
   uv run ldeploy deploy Moderation
   ```

2. 两个项目的 `RpcConfig.Local.AuthTokenFile` / `RpcConfig.Remote.Archive.AuthTokenFile` 已经指向同一个共享文件：
   `tests/local-deploy/.secrets/ARCHIVE_RPC_AUTHTOKEN`；首次部署 Archive 时自动生成 token，Moderation 复用同一文件。
3. 模板里 RPC 默认是关闭的（`RpcConfig.Local.Enabled = false`）；需要在测试配置中开启 Archive 的本地 RPC 并确认两边端口一致：

   `tests/local-deploy/Archive/appsettings.json` 的 `RpcConfig` 节：

   ```json
   {
     "Local": {
       "Enabled": true,
       "Host": "127.0.0.1",
       "Port": 52002
     },
     "Remote": {}
   }
   ```

   `tests/local-deploy/Moderation/appsettings.json` 的 `RpcConfig` 节：

   ```json
   {
     "Local": {
       "Enabled": false
     },
     "Remote": {
       "Archive": {
         "Scheme": "http",
         "Host": "127.0.0.1",
         "Port": 52002
       }
     }
   }
   ```

   格式注意：测试配置是标准严格 JSON（`ConfigLoader` 的 `UnmappedMemberHandling.Disallow` 会拒绝未知键），不要写注释或保留多余字段；字段名与模型保持一致，且应保留原有 `AuthTokenFile` 等字段，不要整节替换丢失它们。
4. 先启动 Archive 再启动 Moderation。再次 `deploy` 不会覆盖你改过的测试配置，只校正密钥路径字段。

### 9.3 自定义目录

```bash
# 所有项目放到自定义测试根目录（共享密钥也随之到 /data/lunarium-test/.secrets）
uv run ldeploy deploy Ticket --root /data/lunarium-test

# 单独把 Ticket 放到临时目录，密钥仍共享默认 root 的 .secrets
uv run ldeploy deploy Ticket --root /data/lunarium-test --dest /tmp/ticket-local
```

TUI 启动时指定根目录：

```bash
uv run ldeploy --root /data/lunarium-test
```

### 9.4 只构建 / 复用构建 / 重置配置

```bash
uv run ldeploy deploy Ticket --dry-run      # 预览计划
uv run ldeploy deploy Ticket               # 重新 dotnet publish
uv run ldeploy deploy Ticket --no-build    # 复用 .staging/Ticket 上次产物
uv run ldeploy deploy Ticket --reset-config # 从模板重建 appsettings.json
```

---

## 10. 文件与元数据说明

### 10.1 `.ldeploy/deploy.json`

```json
{
  "deployed_at": "2026-12-20T08:32:09.967776+00:00",
  "commit": "0c571c5",
  "binary_name": "Lunarium.Bot.Ticket",
  "binary_sha256": "…",
  "binary_size": 92803251,
  "config_file": "appsettings.json",
  "secrets": [
    {
      "name": "TICKET_BOT_TOKEN",
      "path": "/…/tests/local-deploy/.secrets/TICKET_BOT_TOKEN",
      "field": "DeployerConfig.BotTokenFile",
      "kind": "token"
    }
  ]
}
```

### 10.2 `.ldeploy/state.json`

存在即表示有最后一次成功启动的进程记录；读取时会结合 `/proc/<pid>/stat` 校验，进程退出后自动视为无效并清理：

```json
{
  "pid": 12345,
  "proc_start_ticks": "123456789",
  "started_at": "2026-12-20T08:40:00+00:00",
  "binary": "/…/tests/local-deploy/Ticket/Lunarium.Bot.Ticket",
  "console_log": "/…/tests/local-deploy/Ticket/Logs/console.log"
}
```

### 10.3 与生产部署的差异

| 项 | 本地测试部署 `ldeploy` | 生产部署 `build-deploy-tools/deploy.py` |
|---|---|---|
| 目标 | 本机 `tests/local-deploy/` 或自定义目录 | 远端 VPS `/home/cyanflower/services/...` |
| 服务托管 | 直接子进程 + 状态文件 | 用户级 systemd |
| 推送方式 | 本地复制 | SSH + rsync |
| 配置 | 从模板生成并预填固定密钥路径 | 保留服务器真实配置，不上传本地配置 |
| 密钥 | 共享 `.secrets/`，空占位 / 自动生成 RPC token | 服务器现有密钥文件 / 环境变量文件 |
| 备份/回滚 | 不保留旧二进制备份（可重新构建） | `deploy-backup/` + 备份/回滚 |
| 健康判定 | 进程存活 + 查看日志 | systemd active、NRestarts、就绪日志、err 日志 |

---

## 11. 常见问题排查

| 现象 | 原因与处理 |
|---|---|
| `未安装 Textual，无法启动 TUI` | 在 `build-deploy-tools/local-deploy` 执行 `uv sync --extra tui`（或 `uv sync --group dev --extra tui`） |
| `未知项目` / 列表里没有旧 Bot | 工具只发现新标准 Bot；`DataCenter` / `HealthMonitor` / `Summary` / `SearchBot` 不纳入。确认项目有 `build/Bot.props` 和包含四个标准节的 `appsettings.template.json` |
| `无法定位仓库根目录` | 用 `--repo /path/to/Lunarium.Bot.Net` 或设置环境变量 `LUNARIUM_REPO_ROOT` |
| `缺少 dotnet 可执行文件` | 安装 .NET SDK 或先把构建放到暂存目录后用 `--no-build` |
| 部署报配置 JSON 语法错误 | 修复 `tests/local-deploy/<Project>/appsettings.json`，或加 `--reset-config` 从模板重建（会丢失测试配置修改） |
| 启动后立即退出，看日志提示 Token 无效/缺失 | 用 `ldeploy secrets <Project>` 检查空占位文件，通过 `secrets set` 或 TUI `e` 填入测试 Token；注意密钥文件内容为空时程序会回落到环境变量，若环境变量也没有则会报获取 Token 失败 |
| `项目正在运行` 无法部署 | 先 `ldeploy stop <Project>`，或部署时加 `--stop-running` / `--restart-running` |
| 停止超时后出现强制终止 | 进程未在 `--timeout` 内响应 `SIGTERM`，被 `SIGKILL`；可加大 `--timeout` 让 Bot 完成优雅退出 |
| 端口被占用 / RPC 或健康上报冲突 | 测试配置里的 `HealthConfig`、`RpcConfig` 端口默认关闭或与控制端一致；若同时运行生产 Bot 或其它本地实例，请手动调整测试配置端口并避免与生产服务冲突 |
| 修改了配置但启动后行为没变 | 确认启动时 CWD 是测试目录（`ldeploy start` 已保证）；确认程序读取的是测试目录下 `appsettings.json` 而不是源码目录里的配置 |
| `tests/local-deploy/` 文件被提交？ | 根 `.gitignore` 已忽略该目录；如曾强制加入，执行 `git rm -r --cached tests/local-deploy` |
| 旧架构项目将来迁移到新标准 | 当它具备标准模板结构和 `BotConfig<T>` 后会自动出现在列表中，无需改工具 |

---

## 12. 开发与测试

### 12.1 目录结构

```text
build-deploy-tools/local-deploy/
├── pyproject.toml
├── uv.lock
├── README.md
├── src/lunarium_local_deploy/
│   ├── __init__.py
│   ├── __main__.py                 # CLI 入口（ldeploy）
│   ├── core/                       # 零第三方依赖核心
│   │   ├── discovery.py            # 标准 Bot 发现与仓库定位
│   │   ├── config.py               # 模板/现有配置 + 密钥路径固定改写
│   │   ├── secrets.py              # 共享密钥目录/文件、权限、RPC token
│   │   ├── builder.py              # dotnet publish、产物识别、原子复制
│   │   ├── process.py              # 直接子进程启动/停止/日志/PID 校验
│   │   ├── deployer.py             # 部署编排与状态查询
│   │   └── models.py               # 数据模型
│   └── ui/                         # Textual TUI（可选依赖）
│       ├── app.py
│       ├── widgets.py
│       ├── modals.py
│       └── styles/{layout,theme}.tcss
└── tests/
    ├── test_config_and_discovery.py
    ├── test_deploy_and_process.py
    └── test_ui.py
```

### 12.2 开发命令

```bash
cd build-deploy-tools/local-deploy
uv sync --group dev --extra tui
uv run pytest
uv run ruff check src tests
```

- CLI 核心不依赖 Python 第三方包；如果只使用 CLI，可以在没有 Textual 的环境运行（TUI 相关 import 是延迟加载的）。
- 进程管理依赖 Linux `/proc` 与 POSIX 进程组信号，面向 Linux 开发机使用。
- `--no-build` 测试/调试时可直接在 `build-deploy-tools/local-deploy/.staging/<Project>/` 放置可执行文件（例如脚本）验证部署复制、配置生成与权限逻辑，无需每次完整 `dotnet publish`。
