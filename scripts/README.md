# scripts/

仓库级维护脚本索引。其他工具随其数据/配置就近存放，见下方“其他位置”。

## 活跃脚本

| 脚本 | 用途 | 用法 |
|------|------|------|
| `gen-rpc-token.py` | 生成 `Lunarium.RPC.<32位随机串>` 格式的内部 RPC 鉴权 token | `python3 scripts/gen-rpc-token.py` |
| `sync-logs.sh` | 从 `BotCenterVPS-Proxy` 同步 `.log` / `.jsonl` 到本地 | `scripts/sync-logs.sh [LOCAL_FOLDER]`，默认 `synced_logs/`（相对仓库根） |
| `cs_analyzer.py` | 统计 C# 文件总行/代码/注释行 | `python3 scripts/cs_analyzer.py [路径]` |
| `hooks/install.sh` | 安装防 Token 泄露的 pre-commit hook（源文件 `hooks/pre-commit`） | `scripts/hooks/install.sh` |

## 其他位置

| 位置 | 用途 |
|------|------|
| `Discord.Net.Local/sync-discordnet.sh` | 按 `discordnet.version` 同步 vendored Discord.Net 并注入本地 props |
| `build-deploy-tools/deploy.py` | 构建、推送、重启、回滚 Bot（见 `deploy.md`） |
| `build-deploy-tools/local-deploy/` | 本地测试部署工具 `ldeploy`（CLI + Textual TUI，默认输出 `tests/local-deploy/`，见该目录 `README.md`） |
| `src/Lunarium.Bot.Ticket/tools/legacy_migrate.py` | Ticket 旧数据迁移 |

## legacy/

`legacy/` 是本项目早期“每项目生成 `start.sh`/`deploy.sh`/`build.sh`”方案的生成器与文档，已被 `build-deploy-tools/deploy.py` + systemd 取代，仅作历史参考，不再维护。
