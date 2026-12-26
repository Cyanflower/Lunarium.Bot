# deploy.md — 远端部署手册（供 AI 直接执行）

> **读者**：被要求「把 X 部署到服务器」的 AI agent，或照着做的人。
> **一句话**：每一步都有「通过标准」，达不到就停下报告，**不要顺手修别的**。
>
> 本地测试部署（不使用 systemd，复制到 `tests/local-deploy/`，CLI + TUI）见
> [`build-deploy-tools/local-deploy/README.md`](./build-deploy-tools/local-deploy/README.md)。

---

## 0. 30 秒速览

| 项目 | 产物 / ExecStart 名 | 远端目录 | systemd 用户单元 |
|---|---|---|---|
| Ticket | `Lunarium.Bot.Ticket` | `/home/cyanflower/services/Lunarium.Bot/Lunarium.Bot.Ticket` | `lunariumbot-ticket` |
| Archive | `Lunarium.Bot.Archive` | `…/Lunarium.Bot.Archive` | `lunariumbot-archive` |
| Moderation | `Lunarium.Bot.Moderation` | `…/Lunarium.Bot.Moderation` | `lunariumbot-moderation` |
| HealthMonitor | `Lunarium.Bot.HealthMonitor` | `…/Lunarium.Bot.HealthMonitor` | `lunariumbot-healthmonitor` |
| PgSqlMonitor | `Lunarium.Bot.PgSqlMonitor` | `…/Lunarium.Bot.PgSqlMonitor` | `lunariumbot-pgsqlmonitor` |
| DataCenter | `Lunarium.Bot.DataCenter` | `…/Lunarium.Bot.DataCenter` | `lunariumbot-datacenter` |

SSH 别名 **`BotCenterVPS-Jump`**（`User=cyanflower`，`Port 22`，`ProxyJump Lunarium-Orbit`，`BatchMode` 可用）。

- 备选别名：`BotCenterVPS-Proxy`（2222 端口，经本机 `127.0.0.1:7897` 代理）、`BotCenterVPS`（22 端口直连）。Orbit → BotCenterVPS 实测约 3 ms、零丢包，部署默认走 `BotCenterVPS-Jump`；跳板不可用或 22 被阻断时再切备选。
- 远端服务是 **用户级 systemd**：`systemctl --user`，单元在 `~/.config/systemd/user/`，`loginctl` linger 已开启。
- 远端账号是普通用户 `cyanflower`（`sudo` 需要密码）：**不要写 `/etc/systemd/system`，不要 `sudo`**。

**三条执行路径，任选，允许混用：**

- **A. CLI**：`python3 build-deploy-tools/deploy.py deploy Ticket`
- **B. 纯 bash**：本文每步都给了等价命令
- **C. 混合（推荐）**：探查 / 备份 / 排障用 bash，构建 + 推送 + 重启用 CLI

CLI 与 bash 做的事完全等价，**不要两条路同时跑**（会重复构建、重复 restart）。

---

## 0.5 连接前提（SSH 别名）

仓库的 `build-deploy-tools/config.toml` 默认使用 `BotCenterVPS-Jump`（经 `Lunarium-Orbit` 跳板）：

```sshconfig
Host BotCenterVPS-Jump
  HostName 107.172.30.66
  User cyanflower
  Port 22
  IdentityFile ~/.ssh/BotCenterVPS
  ProxyJump Lunarium-Orbit
  ServerAliveInterval 30
  ServerAliveCountMax 3
```

备选别名：

- `BotCenterVPS`：22 端口直连（`HostName 107.172.30.66`，`User cyanflower`，`IdentityFile ~/.ssh/BotCenterVPS`）。
- `BotCenterVPS-Proxy`：2222 端口经本机 7897 代理（需 `ProxyCommand nc -X connect -x 127.0.0.1:7897 %h %p`，`nc` 必须是 OpenBSD netcat）。

要求：

1. 使用 `BotCenterVPS-Jump` 需 `Lunarium-Orbit` 可达且允许 TCP 转发（`AllowTcpForwarding`）。
2. 先用 `ssh -o BatchMode=yes BotCenterVPS-Jump true` 验证；失败先排查跳板 / 本机网络，**不要在服务器上找原因**。
3. 只有切到 `BotCenterVPS-Proxy` 才需要本机 `127.0.0.1:7897` 代理与 OpenBSD `nc`。

下文 bash 示例统一使用 `BotCenterVPS-Jump`。

---

## 1. 先核对事实，不要凭记忆

任何操作前先跑这一段（纯只读）：

```bash
ssh BotCenterVPS-Jump '
  echo "--- 单元 ---"
  for u in lunariumbot-healthmonitor lunariumbot-pgsqlmonitor lunariumbot-ticket lunariumbot-archive lunariumbot-moderation lunariumbot-datacenter; do
    printf "%-28s %-8s %s\n" "$u" "$(systemctl --user is-active $u)" \
      "$(systemctl --user show $u -p ExecStart --value | sed "s/.*path=//;s/ ;.*//")"
  done
  echo "--- 部署目录 ---"; ls -1 /home/cyanflower/services/Lunarium.Bot/
  echo "--- linger ---"; loginctl show-user "$USER" -p Linger --value
  echo "--- 磁盘 ---"; df -h "$HOME" | tail -1
  echo "--- 运行时 ---"; command -v dotnet || echo "dotnet: 不存在"
'
```

必须确认的三件事：

1. **目标单元的 `ExecStart` 指向路径，恰好等于「远端目录 + 产物名」**。不一致就停下——说明单元和历史发布不同步，见 §7。
2. **`Linger=yes`**。否则用户注销后所有 bot 一起停，重启机器也不会自启。
3. **`dotnet` 在服务器上不存在**。所以发布物必须是**自包含单文件**；出现 `.dll` 说明发布形态错了，不要上传。

注意：所有 systemd 操作都必须带 `--user`。不带 `--user` 会去操作系统级 manager，结果是 `Unit ... not found`。

---

## 2. 环境事实（这些值不要重新推导）

| 事实 | 值 |
|---|---|
| 部署根 | `/home/cyanflower/services/Lunarium.Bot` |
| 部署目录结构 | `<根>/<产物名>`，目录名与产物名相同 |
| SSH | `BotCenterVPS-Jump` → `cyanflower@107.172.30.66:22`，经 `Lunarium-Orbit` 跳板（`ProxyJump`）；备选 `BotCenterVPS-Proxy` / `BotCenterVPS` |
| 服务托管 | **用户级 systemd**：`systemctl --user`，单元在 `~/.config/systemd/user/` |
| 开机自启 | `loginctl` linger 已开启（`Linger=yes`） |
| 服务器运行时 | **没有 .NET**，只能跑自包含单文件 |
| 单文件解压目录 | 单元里设了 `DOTNET_BUNDLE_EXTRACT_BASE_DIR=<部署目录>/.bundle` |
| Token 位置 | 标准 Bot 支持 `DeployerConfig.BotTokenFile` 独立 `0600` 绝对路径密钥文件（优先）或回落到 `~/.config/lunariumbot/<slug>.env` 环境变量（`600 cyanflower:cyanflower`，slug = ticket / archive / moderation / healthmonitor / datacenter） |
| 服务依赖 | 单元 `After=`/`Wants=` 含用户单元 `LunariumBot.NET.DB.service` |
| 停机预算 | 单元 `TimeoutStopSec=150`，程序 `ShutdownTimeout=120` |
| 重启策略 | `Restart=always` + `RestartSec=10` + `StartLimitIntervalSec=300`/`Burst=10` |

**部署目录同时也是运行时数据目录**，里面混着这些**不属于发布产物**的东西：

```
appsettings.json / appsettings.jsonc      ← 服务器真实配置（绝不覆盖）
Logs/  storage/  data/  KeyValueStore/  DocumentStore/  sqllog/  Resources/  dist/   ← 运行时数据
deploy-backup/                             ← 旧二进制与 JSON 配置备份（deploy.py 维护，保留最近 2 份）
.bundle/                                   ← 单文件解压缓存
```

---

## 3. 硬性禁令

| 禁止 | 后果 |
|---|---|
| `rsync --delete` | 删除 `appsettings.json`、`Logs/`、`storage/`、`deploy-backup/`、`.bundle/` —— **生产数据丢失** |
| `rsync --inplace` | 覆写正在运行的可执行文件 → `ETXTBSY: Text file busy` |
| rsync 目标写 `~` | `~` 靠远端 shell 展开，与单元里的绝对路径不一致 → **推了新文件但跑的还是旧的** |
| 上传 `appsettings.json` / `appsettings.health.json` | 覆盖服务器真实配置，bot 可能直接起不来 |
| 把 token 写进 `.service` 文件 | 单元权限 `644`，token 泄漏 |
| 用 `sudo` / 写 `/etc/systemd/system` | 该账号无免密 sudo；系统级单元不存在，写了也不生效 |
| `systemctl` 不带 `--user` | 查/重启的是系统级 manager → `Unit not found`，或根本不是实际运行的服务 |
| 删除 `~/.config/lunariumbot/*.env` | 单元启动时缺 token，服务起不来 |
| `systemctl --user stop` 后不收尾 | 服务保持下线 |
| 在服务器上 `dotnet build` | 没有 dotnet |
| 未经确认改 `~/.config/systemd/user/lunariumbot-*.service` | 可能把 `After=` 等业务依赖改掉 |

---

## 4. 标准流程

```mermaid
flowchart LR
    A[预检] --> B[dotnet publish]
    B --> C[剔除本地配置]
    C --> D[备份旧二进制与配置]
    D --> E[rsync]
    E --> F[sha256 比对]
    F --> G[restart]
    G --> H[健康判定]
    H -->|失败| I[journalctl + 回滚]
```

### Step 1 构建

```bash
STAGING=build-deploy-tools/.staging/Ticket
rm -rf "$STAGING"
dotnet publish src/Lunarium.Bot.Ticket/Lunarium.Bot.Ticket.csproj \
  -c Release -o "$STAGING" --nologo
```

CLI：`python3 build-deploy-tools/deploy.py build Ticket`

**通过标准**：`rm` 后的目录里只包含 1 个可执行文件 + 配置模板——采用统一 `HealthConfig` 的标准 Bot（`Ticket` / `Archive` / `Moderation` / `HealthMonitor` / `DataCenter` / `_template`）共 **2 个文件**（可执行 + `appsettings.template.json`；`DataCenter` 另含 `Resources/` 资源目录，不再包含 `appsettings.health.template.json`）。出现 `.dll` / `.pdb` 即为发布形态错误，停下。

### Step 2 剔除本地配置

```bash
rm -f "$STAGING/appsettings.json" "$STAGING/appsettings.health.json"
```

CLI 自动完成（`local_artifact.exclude`）。

### Step 3 备份现行产物（回滚点）

CLI：`push` / `deploy` 会在推送前自动把远端旧二进制与 `appsettings*.json(c)` 配置归档到
`<部署目录>/deploy-backup/`，每类只保留最近 `backup.keep` 份（默认 2）；内容未变化不会重复备份，
备份失败会中止推送。无需手工执行。

纯 bash 路径等价命令：

```bash
REMOTE=/home/cyanflower/services/Lunarium.Bot/Lunarium.Bot.Ticket
BD="$REMOTE/deploy-backup"
TS=$(date +%Y%m%d_%H%M%S)
ssh BotCenterVPS-Jump "mkdir -p $BD && cp -p $REMOTE/Lunarium.Bot.Ticket $BD/Lunarium.Bot.Ticket.bak_$TS && ls -1 $BD/Lunarium.Bot.Ticket.bak_* | sort -r | tail -n +3 | xargs -r rm -f --"
```

复制正在运行的二进制是安全的（运行中的进程持有旧 inode）；**不要提前 `mv` 走当前二进制**，否则推送失败时 `ExecStart` 会悬空。

### Step 4 推送

```bash
ssh BotCenterVPS-Jump "mkdir -p $REMOTE"
rsync -av --partial --info=progress2 --chmod=F755 \
      "$STAGING/" "BotCenterVPS-Jump:$REMOTE/"
```

CLI：`python3 build-deploy-tools/deploy.py push Ticket`（构建 + 推送 + 校验，不重启）

**通过标准**：rsync 退出码 0，且 `Transfer starting` 之后有实际传输字节（产物没变时可以只有几十字节的 json）。

### Step 5 校验

```bash
sha256sum "$STAGING/Lunarium.Bot.Ticket"
ssh BotCenterVPS-Jump "sha256sum $REMOTE/Lunarium.Bot.Ticket"
```

**通过标准**：两行哈希逐字相同。不同就重新推送，不要继续。

### Step 6 重启

```bash
ssh BotCenterVPS-Jump 'systemctl --user restart lunariumbot-ticket'
```

CLI：`python3 build-deploy-tools/deploy.py restart Ticket`（含健康判定）

注意：单元 `TimeoutStopSec=150`，优雅退出最长要等 2.5 分钟。**命令超时要给到 ≥180s**，否则会误判失败。

### Step 7 健康判定（三步，缺一不可）

```bash
sleep 3
ssh BotCenterVPS-Jump 'systemctl --user is-active lunariumbot-ticket'
ssh BotCenterVPS-Jump 'systemctl --user show lunariumbot-ticket -p NRestarts -p MainPID'
ssh BotCenterVPS-Jump 'journalctl --user -u lunariumbot-ticket -n 40 --no-pager -o short-iso'
ssh BotCenterVPS-Jump 'journalctl --user -u lunariumbot-ticket --since "2 minutes ago" -p err --no-pager'
```

> 服务器时区是 **UTC**：journal 行首是 `+00:00`，而程序自己打印的日志行是 `+08:00`。按 `MainPID` / 内容对齐，不要被时间差误导。

**通过标准（全部满足）**：

1. `is-active` → `active`
2. `MainPID` 是一个新的非 0 值，且 `NRestarts` 没有持续增长（`Restart=always` 下崩溃循环里也会瞬间 `active`）
3. 最近日志里出现 bot 自己的就绪标志（Ticket/Archive 是 `🎉 Bot 已就绪`，DataCenter 是 `Listener` 正常输出）
4. `-p err` 自重启以来无输出

任一条不满足：**先回滚，再分析**（§6）。

---

## 5. 必须先问人的情况

- 要删除远端任何文件或目录
- 要修改 `~/.config/systemd/user/lunariumbot-*.service` 或 `~/.config/lunariumbot/*.env`
- 服务将失去响应超过 2 分钟
- 目标项目不在 §0 的表里（例如 ReleaseBot —— 它是停用状态，不是部署目标）
- 判不清某一步的结果时

---

## 6. 回滚

CLI：`python3 build-deploy-tools/deploy.py rollback Ticket`（取 `deploy-backup` 最新一份二进制，原子替换并重启 + 健康判定）

纯 bash：

```bash
ssh BotCenterVPS-Jump '
  D=/home/cyanflower/services/Lunarium.Bot/Lunarium.Bot.Ticket
  BAK=$(ls -1 "$D/deploy-backup/Lunarium.Bot.Ticket.bak_"* | sort -r | head -1)
  cp -p "$BAK" "$D/.rollback.tmp"
  mv -f "$D/.rollback.tmp" "$D/Lunarium.Bot.Ticket"
  systemctl --user restart lunariumbot-ticket
  sleep 3; systemctl --user is-active lunariumbot-ticket
'
```

必须用「临时文件 + `mv`」覆盖，直接 `cp` 覆盖运行中的二进制会 `ETXTBSY`。

回滚后仍需执行 §4 Step 7 的完整健康判定。

回滚**不会**自动恢复 `appsettings*` 或运行时数据；`deploy-backup/` 中的 JSON 配置备份仅留档，需要时手动取用。

---

## 7. 故障处置

| 症状 | 先查 | 处置 |
|---|---|---|
| `ssh` 立即失败 / `ProxyJump` 报错 | `Lunarium-Orbit` 是否可达、是否允许 TCP 转发；备选再查本机 `127.0.0.1:7897` 代理与 `nc -X` | 先排查跳板；跳板不可用时改用 `BotCenterVPS`（22 直连）或 `BotCenterVPS-Proxy`（经 7897 代理，需 OpenBSD netcat） |
| `Unit lunariumbot-ticket.service not found` | 命令是否漏了 `--user` | 用户级单元必须 `systemctl --user` / `journalctl --user` |
| `Failed to connect to bus` | 当前会话是否真的以 `cyanflower` 登录 | 不要从 root/cron 里跑 `systemctl --user`；先 `ssh BotCenterVPS-Jump` 登录再执行 |
| `systemctl --user start` 报 `status=159` / `Failed at step EXEC` | `ls -l <部署目录>/.bundle` | 单文件解压目录不可写。确认单元里有 `DOTNET_BUNDLE_EXTRACT_BASE_DIR` 且指向部署目录 |
| `status=203/EXEC` | `systemctl --user show -p ExecStart` | `ExecStart` 路径不存在 → 产物名与单元不一致，改单元或改名（须先问人） |
| `is-active` 抖动、`NRestarts` 增长 | `journalctl --user -u X -n 80` | 崩溃循环。先回滚，再带着日志分析；不要靠 `restart` 反复试 |
| 上传成功但行为像旧版 | `sha256sum` 两侧比对 | 大概率推到了错目录（`~` 或被 shell 展开的路径） |
| rsync 报 `Text file busy` | 命令里是否有 `--inplace` | 去掉 `--inplace` |
| rsync 后远端配置丢了 | 命令里是否有 `--delete` | 从 `deploy-backup/` 中的 appsettings JSON 备份恢复 |
| 发布物含 `.dll` | `Bot.props` 是否被 Import | 缺 `build/Bot.props` 会发布成框架依赖，服务器无 .NET 起不来 |
| 重启机器后 bot 没起来 | `loginctl show-user cyanflower -p Linger` | `Linger=yes` 才能开机拉起用户服务；需 `loginctl enable-linger cyanflower`（提权） |

---

## 8. 交付报告格式

部署结束后按这个结构汇报，别写成叙事：

```
项目: Ticket
提交: <git rev-parse --short HEAD>（工作区是否干净: 是/否）
产物: Lunarium.Bot.Ticket  85.0 MiB  sha256=ab12…（本地=远端 ✓）
推送: rsync rc=0，传输 <n> 字节
重启: systemctl --user restart 耗时 <n>s，MainPID <old>→<new>，NRestarts=<n>
健康: active / 就绪日志已出现 / 自重启以来 0 条 error
回滚点: <部署目录>/deploy-backup/Lunarium.Bot.Ticket.bak_<ts>
残留风险: <无 / 具体说明>
```

---

## 9. 非部署目标与已知遗留

| 项 | 状态 |
|---|---|
| `Lunarium.Bot.ReleaseBot` 目录 | 已归档至本地 `Reference/Old/Lunarium.Bot.ReleaseBot.tar.xz`，远端已清理；不是部署目标 |
| `lunariumbot-releasebot.service`（用户单元） | 停用，当前远端无单元文件；`releasebot.env` 已删除 |
| `Lunarium.Bot.ReleaseBotTest` 目录 | 已删除，无单元 |
| 单元备份 | 2026-10-28 旧单元备份已移除；路径迁移备份位于 `~/migration-archive/20261217_182851/units/` |
| 旧服务器 `BotCenterVPS-Old`（`107.175.79.24`） | `/root/services/...` 是历史现场，新部署不再使用；除非明确要求，不要连 |
| `SearchBot` | 仓库内仍无法编译（引用已删除的 Logger/Scheduler），**不可部署** |

---

## 10. 执行完自查

1. 是否只动了目标项目、目标目录？
2. `appsettings*`、`Logs/`、`storage/`、`.bundle/` 是否原样存在（mtime 不变）？
3. 单元文件是否未被修改（除显式获准）？
4. 回滚点是否创建、路径是否写进报告？
5. 全部六个服务的最终状态（`systemctl --user is-active`）是否都还是 `active`（含**未部署**的那些）？
