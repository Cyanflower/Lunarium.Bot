using System.Collections.Concurrent;
using System.Globalization;
using Lunarium.Bot.PgSqlMonitor.Model;
using Lunarium.Bot.PgSqlMonitor.Probing;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.PgSqlMonitor.Monitoring;

/// <summary>向 <c>HealthMonitor</c> 上报故障/恢复的最小抽象（便于单测断言全部 13 类去重告警闭环）。</summary>
internal interface IPgIncidentSink
{
    void Report(string category, IncidentSeverity severity, string title, string? detail, string dedupeKey);
    void Resolve(string category, string dedupeKey, string title, string? detail = null);
}

/// <summary>PostgreSQL 健康阈值评估与活跃告警状态机。</summary>
internal sealed class PgHealthEvaluator
{
    private readonly ThresholdsConfig _thresholds;
    private readonly IPgIncidentSink _sink;
    private readonly ConcurrentDictionary<string, byte> _activeKeys = new(StringComparer.Ordinal);

    private int _isConnected;
    private int _lastRttMs;
    private string? _lastConnectionError;

    public PgHealthEvaluator(ThresholdsConfig thresholds, IPgIncidentSink sink)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        ArgumentNullException.ThrowIfNull(sink);
        _thresholds = thresholds;
        _sink = sink;
    }

    public bool IsConnected => Volatile.Read(ref _isConnected) != 0;

    public string? LastConnectionError => Volatile.Read(ref _lastConnectionError);

    public (string ConnectionState, int LatencyMs) CaptureHeartbeatState() =>
        Volatile.Read(ref _isConnected) != 0
            ? ("Connected", Volatile.Read(ref _lastRttMs))
            : ("Disconnected", 0);

    public void RecordConnectionFailure(Exception ex, SystemdBriefStatus? unitStatus)
    {
        Volatile.Write(ref _isConnected, 0);
        Volatile.Write(ref _lastRttMs, 0);
        var errorText = $"{ex.GetType().Name}: {ex.Message}";
        Volatile.Write(ref _lastConnectionError, errorText);

        var detail = unitStatus is not null
            ? $"{errorText}\n单元状态: {unitStatus.UnitName} = {unitStatus.ActiveState}/{unitStatus.SubState} (Result={unitStatus.Result}, NRestarts={unitStatus.NRestarts})"
            : errorText;

        Trigger("DB", IncidentSeverity.Critical, "PostgreSQL 连接失败", detail, "db-connect");
    }

    public void EvaluateCoreMetrics(PgCoreSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        Volatile.Write(ref _isConnected, 1);
        Volatile.Write(ref _lastRttMs, sample.Raw.RttMs);
        Volatile.Write(ref _lastConnectionError, null);
        ResolveIfActive("DB", "db-connect", "PostgreSQL 连接已恢复", $"RTT={sample.Raw.RttMs} ms");

        // 1. 连接占比
        if (sample.ConnectionUsagePercent >= _thresholds.ConnectionUsageErrorPercent)
        {
            Trigger(
                "DB",
                IncidentSeverity.Error,
                "PostgreSQL 连接数接近上限",
                string.Create(CultureInfo.InvariantCulture, $"当前 {sample.Raw.TotalConnections}/{sample.Raw.MaxConnections} ({sample.ConnectionUsagePercent:F1}%)"),
                "pg-conn-usage");
        }
        else if (sample.ConnectionUsagePercent >= _thresholds.ConnectionUsageWarnPercent)
        {
            Trigger(
                "DB",
                IncidentSeverity.Warning,
                "PostgreSQL 连接数偏高",
                string.Create(CultureInfo.InvariantCulture, $"当前 {sample.Raw.TotalConnections}/{sample.Raw.MaxConnections} ({sample.ConnectionUsagePercent:F1}%)"),
                "pg-conn-usage");
        }
        else
        {
            ResolveIfActive(
                "DB",
                "pg-conn-usage",
                "PostgreSQL 连接数已回落",
                string.Create(CultureInfo.InvariantCulture, $"当前 {sample.Raw.TotalConnections}/{sample.Raw.MaxConnections}"));
        }

        // 2. 缓存命中率（仅在有足够块活动且非首帧异常时评估）
        if (sample.CacheHitPercent is { } cacheHit && (sample.Raw.BlksHit + sample.Raw.BlksRead) > 0)
        {
            if (cacheHit < _thresholds.CacheHitErrorPercent)
            {
                Trigger(
                    "DB",
                    IncidentSeverity.Error,
                    "PostgreSQL 缓存命中率过低",
                    string.Create(CultureInfo.InvariantCulture, $"当前 {cacheHit:F2}%（阈值 < {_thresholds.CacheHitErrorPercent:F1}%）"),
                    "pg-cache-hit");
            }
            else if (cacheHit < _thresholds.CacheHitWarnPercent)
            {
                Trigger(
                    "DB",
                    IncidentSeverity.Warning,
                    "PostgreSQL 缓存命中率偏低",
                    string.Create(CultureInfo.InvariantCulture, $"当前 {cacheHit:F2}%（阈值 < {_thresholds.CacheHitWarnPercent:F1}%）"),
                    "pg-cache-hit");
            }
            else
            {
                ResolveIfActive(
                    "DB",
                    "pg-cache-hit",
                    "PostgreSQL 缓存命中率已恢复",
                    string.Create(CultureInfo.InvariantCulture, $"当前 {cacheHit:F2}%"));
            }
        }

        // 3. 探活 RTT
        if (sample.Raw.RttMs >= _thresholds.RttErrorMs)
        {
            Trigger("DB", IncidentSeverity.Error, "PostgreSQL 探活延迟过高", $"SELECT 1 RTT={sample.Raw.RttMs} ms", "pg-rtt");
        }
        else if (sample.Raw.RttMs >= _thresholds.RttWarnMs)
        {
            Trigger("DB", IncidentSeverity.Warning, "PostgreSQL 探活延迟偏高", $"SELECT 1 RTT={sample.Raw.RttMs} ms", "pg-rtt");
        }
        else
        {
            ResolveIfActive("DB", "pg-rtt", "PostgreSQL 探活延迟已恢复", $"SELECT 1 RTT={sample.Raw.RttMs} ms");
        }

        // 4. 死锁增量
        if (sample.DeadlockDelta > 0)
        {
            Trigger("DB", IncidentSeverity.Warning, "PostgreSQL 检测到死锁增量", $"本周期新增死锁 {sample.DeadlockDelta} 次", "pg-deadlocks");
        }
        else
        {
            ResolveIfActive("DB", "pg-deadlocks", "PostgreSQL 未再出现新增死锁");
        }

        // 5. 临时文件速率
        if (sample.TempMbPerMin is { } tmpMb)
        {
            if (tmpMb >= _thresholds.TempBytesPerMinErrorMb)
            {
                Trigger("DB", IncidentSeverity.Error, "PostgreSQL 临时文件写入激增", string.Create(CultureInfo.InvariantCulture, $"{tmpMb:F1} MB/m"), "pg-temp-bytes");
            }
            else if (tmpMb >= _thresholds.TempBytesPerMinWarnMb)
            {
                Trigger("DB", IncidentSeverity.Warning, "PostgreSQL 临时文件写入偏高", string.Create(CultureInfo.InvariantCulture, $"{tmpMb:F1} MB/m"), "pg-temp-bytes");
            }
            else
            {
                ResolveIfActive("DB", "pg-temp-bytes", "PostgreSQL 临时文件写入已回落", string.Create(CultureInfo.InvariantCulture, $"{tmpMb:F1} MB/m"));
            }
        }
    }

    public void EvaluateActivity(PgActivitySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // 长查询
        if (snapshot.LongQueries.Count > 0)
        {
            var worst = snapshot.LongQueries[0];
            var severity = worst.DurationSeconds >= _thresholds.LongQueryErrorSeconds
                ? IncidentSeverity.Error
                : IncidentSeverity.Warning;
            Trigger(
                "DB",
                severity,
                $"PostgreSQL 存在 {snapshot.LongQueries.Count} 个超长查询",
                FormatSessionDetail(worst),
                "pg-long-query");
        }
        else
        {
            ResolveIfActive("DB", "pg-long-query", "PostgreSQL 超长查询已清除");
        }

        // Idle in transaction
        if (snapshot.IdleInTransactions.Count > 0)
        {
            var worst = snapshot.IdleInTransactions[0];
            var severity = worst.DurationSeconds >= _thresholds.IdleInTxErrorSeconds
                ? IncidentSeverity.Error
                : IncidentSeverity.Warning;
            Trigger(
                "DB",
                severity,
                $"PostgreSQL 存在 {snapshot.IdleInTransactions.Count} 个长空闲事务",
                FormatSessionDetail(worst),
                "pg-idle-tx");
        }
        else
        {
            ResolveIfActive("DB", "pg-idle-tx", "PostgreSQL 长空闲事务已清除");
        }

        // 锁阻塞
        if (snapshot.LockWaiters.Count > 0)
        {
            var worst = snapshot.LockWaiters[0];
            var severity = worst.DurationSeconds >= _thresholds.LockWaitErrorSeconds
                ? IncidentSeverity.Error
                : IncidentSeverity.Warning;
            var blockers = worst.BlockingPids.Count > 0 ? string.Join(",", worst.BlockingPids) : "未知";
            Trigger(
                "DB",
                severity,
                $"PostgreSQL 存在 {snapshot.LockWaiters.Count} 个锁等待会话",
                $"被阻塞 PID={worst.Pid}，阻塞源 PID=[{blockers}]\n{FormatSessionDetail(worst)}",
                "pg-lock-wait");
        }
        else
        {
            ResolveIfActive("DB", "pg-lock-wait", "PostgreSQL 锁等待阻塞已解除");
        }
    }

    public void EvaluateMaintenance(
        PgMaintenanceSnapshot maintenance,
        BackupStatusSnapshot backup,
        SslCertStatusSnapshot cert,
        SslCertCheckConfig certConfig)
    {
        ArgumentNullException.ThrowIfNull(maintenance);
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(cert);
        ArgumentNullException.ThrowIfNull(certConfig);

        // 死元组
        var bloated = maintenance.TopDeadTables
            .FirstOrDefault(t => t.DeadTuples >= _thresholds.DeadTupleWarnCount && t.DeadRatio >= _thresholds.DeadTupleWarnRatio);
        if (bloated is not null)
        {
            Trigger(
                "DB",
                IncidentSeverity.Warning,
                "PostgreSQL 表死元组膨胀",
                string.Create(CultureInfo.InvariantCulture, $"{bloated.SchemaName}.{bloated.TableName}: dead={bloated.DeadTuples}, live={bloated.LiveTuples} ({bloated.DeadRatio * 100:F1}%)"),
                "pg-dead-tuples");
        }
        else
        {
            ResolveIfActive("DB", "pg-dead-tuples", "PostgreSQL 表死元组已恢复正常");
        }

        // XID 回卷水位
        if (maintenance.MaxXidAge >= _thresholds.XidAgeErrorCount)
        {
            Trigger("DB", IncidentSeverity.Error, "PostgreSQL XID 年龄严重偏高", $"MaxXidAge={maintenance.MaxXidAge}", "pg-xid-age");
        }
        else if (maintenance.MaxXidAge >= _thresholds.XidAgeWarnCount)
        {
            Trigger("DB", IncidentSeverity.Warning, "PostgreSQL XID 年龄偏高", $"MaxXidAge={maintenance.MaxXidAge}", "pg-xid-age");
        }
        else
        {
            ResolveIfActive("DB", "pg-xid-age", "PostgreSQL XID 年龄正常", $"MaxXidAge={maintenance.MaxXidAge}");
        }

        // 备份
        if (backup.Enabled)
        {
            if (!backup.Healthy)
            {
                Trigger("Backup", IncidentSeverity.Error, "PostgreSQL 备份检查异常", backup.Summary, "pg-backup");
            }
            else
            {
                ResolveIfActive("Backup", "pg-backup", "PostgreSQL 备份状态已恢复正常", backup.Summary);
            }
        }
        else
        {
            ResolveIfActive("Backup", "pg-backup", "PostgreSQL 备份检查已禁用");
        }

        // SSL 证书
        if (cert.Enabled)
        {
            if (!cert.Exists || cert.Error is not null || cert.DaysRemaining is null)
            {
                Trigger("SSL", IncidentSeverity.Error, "PostgreSQL SSL 证书不可读", cert.Error ?? "未知错误", "pg-ssl-cert");
            }
            else if (cert.DaysRemaining <= certConfig.ErrorDaysBeforeExpiry)
            {
                Trigger(
                    "SSL",
                    cert.DaysRemaining <= 0 ? IncidentSeverity.Critical : IncidentSeverity.Error,
                    "PostgreSQL SSL 证书即将到期",
                    string.Create(CultureInfo.InvariantCulture, $"剩余 {cert.DaysRemaining.Value:F1} 天（到期 {cert.NotAfter:yyyy-MM-dd}）"),
                    "pg-ssl-cert");
            }
            else if (cert.DaysRemaining <= certConfig.WarnDaysBeforeExpiry)
            {
                Trigger(
                    "SSL",
                    IncidentSeverity.Warning,
                    "PostgreSQL SSL 证书到期预警",
                    string.Create(CultureInfo.InvariantCulture, $"剩余 {cert.DaysRemaining.Value:F1} 天（到期 {cert.NotAfter:yyyy-MM-dd}）"),
                    "pg-ssl-cert");
            }
            else
            {
                ResolveIfActive(
                    "SSL",
                    "pg-ssl-cert",
                    "PostgreSQL SSL 证书有效期正常",
                    string.Create(CultureInfo.InvariantCulture, $"剩余 {cert.DaysRemaining.Value:F0} 天"));
            }
        }
        else
        {
            ResolveIfActive("SSL", "pg-ssl-cert", "PostgreSQL SSL 证书检查已禁用");
        }
    }

    private void Trigger(string category, IncidentSeverity severity, string title, string? detail, string dedupeKey)
    {
        _activeKeys[$"{category}:{dedupeKey}"] = 1;
        _sink.Report(category, severity, title, detail, dedupeKey);
    }

    private void ResolveIfActive(string category, string dedupeKey, string title, string? detail = null)
    {
        if (!_activeKeys.TryRemove($"{category}:{dedupeKey}", out _))
        {
            return;
        }

        _sink.Resolve(category, dedupeKey, title, detail);
    }

    private static string FormatSessionDetail(PgSessionAlertInfo s)
    {
        var app = string.IsNullOrWhiteSpace(s.ApplicationName) ? "(none)" : s.ApplicationName;
        var sql = string.IsNullOrWhiteSpace(s.QuerySnippet) ? "(empty)" : s.QuerySnippet;
        return string.Create(CultureInfo.InvariantCulture, $"PID={s.Pid} · App={app} · 持续 {s.DurationSeconds:F0}s\nSQL: {sql}");
    }
}
