# Lunarium.Bot.PgSqlMonitor 设计说明

> 无 Discord 轻探针守护进程（零 WebSocket / REST 依赖，目标常驻内存 ~35–55 MB），通过本机环回 HTTP 向 `Lunarium.Bot.HealthMonitor` 上报存活心跳、周期任务、13 类去重故障闭环与独立 🐘 PostgreSQL 17 面板快照（`POST /api/health/panel`）。

## 1. 核心架构

- **入口**：`Program.cs` 四段式；`PgSqlMonitorService` 管理双层 DI 私有容器与 3 个 `PeriodicTimer` 循环。
- **最小权限只读采集**（`Probing/NpgsqlProbe.cs`）：
  - `NpgsqlDataSource`（`MaxPoolSize = 2`，`MinPoolSize = 0`，`CommandTimeout = 5s`，`SslMode = Require` 兼容自签证书）。
  - 仅使用 PG 内置只读角色 `pg_monitor`，不读写任何业务表。
  - 自动探测 `pg_stat_statements`（未启用时每 10 分钟重检并优雅降级）及 PG 17 `pg_stat_checkpointer` / `pg_stat_wal`。
- **本地产物与兜底诊断**（`Probing/LocalArtifactProbe.cs`）：
  - 可开关的备份目录新鲜度/体积检查（`BackupCheck.Enabled`）；
  - SSL 公钥证书有效期检查（`X509CertificateLoader.LoadCertificateFromFile`）；
  - 仅连库失败时执行白名单校验后的只读 `systemctl --user show <unit>`。
- **安全差分与面板构建**（`Monitoring/`）：
  - `PgMetricsEngine`：`RingBuffer<PgCoreSample>(60)`，识别 PG 重启或统计重置防止负数 TPS/WAL；5 格 15m 时间轴桶聚合。
  - `PgPanelBuilder`：5 行概览（含 `CONN` 分数进度条）+ 3×3 inline 字段 + Braille 1h 趋势，由 `HealthMonitor` 托管渲染在宿主机面板与 Bot 汇总卡之间。
  - `PgHealthEvaluator`：13 个去重告警闭环（`db-connect`、`pg-conn-usage`、`pg-cache-hit`、`pg-rtt`、`pg-long-query`、`pg-idle-tx`、`pg-lock-wait`、`pg-deadlocks`、`pg-temp-bytes`、`pg-dead-tuples`、`pg-xid-age`、`pg-backup`、`pg-ssl-cert`）。

## 2. 调度周期

| JobId | 周期 | 职责 |
| --- | --- | --- |
| `pg-core-sample` | `60s` | `SELECT 1` RTT、库大小、连接分布、TPS/缓存命中/WAL/检查点差分并推送面板 |
| `pg-activity-check` | `30s` | 超长查询、长 `idle in transaction`、锁等待阻塞链、`pg_stat_statements` Top 3 |
| `pg-maintenance-check` | `15m` | 死元组 Top 5、`age(datfrozenxid)`、备份新鲜度与 SSL 证书到期检查 |

## 3. 密钥与配置

- `appsettings.json` 不入库，只提交 `appsettings.template.json`。
- PG 密码仅从 `Database.PasswordFile`（`0600`，推荐 `~/.secret/Lunarium.Bot.Db/PGSQL_MONITOR`）或环境变量 `PGSQL_MONITOR_PASSWORD` 读取。
- `HealthConfig.AuthTokenFile` 共用 `~/.secret/Lunarium.Bot.Rpc/HEALTH_RPC_MONITOR`。
