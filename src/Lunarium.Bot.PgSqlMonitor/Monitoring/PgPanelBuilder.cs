using System.Globalization;
using Lunarium.Bot.PgSqlMonitor.Model;
using Lunarium.Bot.PgSqlMonitor.Probing;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.PgSqlMonitor.Monitoring;

/// <summary>构建推送给 <c>HealthMonitor</c> 的 🐘 PostgreSQL 性能与健康 Embed 面板快照（与宿主机面板风格统一）。</summary>
public static class PgPanelBuilder
{
    public static (PanelStatusLevel StatusLevel, string Description, List<PanelFieldSpec> Fields) Build(
        PgMetricsSnapshot metrics,
        PgActivitySnapshot? activity,
        PgMaintenanceSnapshot? maintenance,
        BackupStatusSnapshot? backup,
        SslCertStatusSnapshot? cert,
        bool isConnected,
        string? lastError,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(metrics);

        var nowUnix = now.ToUnixTimeSeconds();
        var latest = metrics.Latest;

        if (!isConnected || latest is null)
        {
            var errText = string.IsNullOrWhiteSpace(lastError) ? "等待首帧采样或连接不可用" : HealthProtoLimits.Truncate(lastError, 240)!;
            var offlineDesc =
                $"**🐘 数据库概览**\n" +
                $"报告于: <t:{nowUnix}:f> | <t:{nowUnix}:R>\n" +
                $"状态: 🔴 连接异常\n" +
                $"原因: {errText}";

            return (
                PanelStatusLevel.Critical,
                offlineDesc,
                [
                    new PanelFieldSpec { Name = "最近成功采样", Value = latest is not null ? $"<t:{latest.SampledAt.ToUnixTimeSeconds()}:R>" : "暂无", Inline = true },
                    new PanelFieldSpec { Name = "SSL 证书", Value = FormatCertField(cert), Inline = true },
                    new PanelFieldSpec { Name = "备份状态", Value = FormatBackupField(backup), Inline = true },
                ]);
        }

        var raw = latest.Raw;
        var hasCritical = false;
        var hasDegraded = false;
        if ((activity?.LockWaiters.Count ?? 0) > 0
            || (backup is { Enabled: true, Healthy: false })
            || (cert is { Enabled: true } && (cert.Error is not null || cert.DaysRemaining is < 7)))
        {
            hasDegraded = true;
        }

        if (cert is { Enabled: true } && (cert.DaysRemaining is < 0 || !cert.Exists))
        {
            hasCritical = true;
        }

        if ((activity?.LongQueries.Count ?? 0) > 0 || (activity?.IdleInTransactions.Count ?? 0) > 0)
        {
            hasDegraded = true;
        }

        var statusLevel = hasCritical
            ? PanelStatusLevel.Critical
            : hasDegraded
                ? PanelStatusLevel.Degraded
                : PanelStatusLevel.Ok;

        var statusBadge = statusLevel switch
        {
            PanelStatusLevel.Critical => "🔴 异常",
            PanelStatusLevel.Degraded => "🟡 需关注",
            _ => "🟢 正常",
        };

        var connBar = PgSparklineFormatter.FormatProgressBar(latest.ConnectionUsagePercent, width: 10);
        var connPct = string.Create(CultureInfo.InvariantCulture, $"{latest.ConnectionUsagePercent:F0}%");
        var uptime = raw.PostMasterStartTime is { } st ? PgSparklineFormatter.FormatDuration(now - st) : "N/A";
        var shortVersion = raw.ServerVersion.Split(' ')[0];

        var description =
            $"**🐘 数据库概览**\n" +
            $"报告于: <t:{nowUnix}:f> | <t:{nowUnix}:R>\n" +
            $"PostgreSQL {shortVersion} · {raw.DatabaseName} · {PgSparklineFormatter.FormatBytes(raw.DatabaseSizeBytes)} · {statusBadge}\n" +
            $"运行 {uptime} · 活跃 {raw.ActiveConnections} / 空闲 {raw.IdleConnections} / 事务空闲 {raw.IdleInTxConnections} / 等锁 {raw.WaitingConnections}\n" +
            $"CONN `{connBar}` {connPct} ({raw.TotalConnections} / {raw.MaxConnections})";

        var tpsBar = PgSparklineFormatter.FormatBuckets(metrics.TpsTimeline.Buckets);
        var tpsText = latest.Tps is { } tps
            ? string.Create(CultureInfo.InvariantCulture, $"{tpsBar} {tps:F1}/s\n回滚 {latest.RollbackPercent ?? 0:F1}% · 峰 {metrics.TpsTimeline.Peak1h ?? tps:F1}/s")
            : $"{tpsBar} 采集中\n等待下一帧差分";

        var cacheBar = PgSparklineFormatter.FormatBuckets(metrics.CacheHitTimeline.Buckets, scaleMax: 100.0);
        var cacheText = latest.CacheHitPercent is { } ch
            ? string.Create(CultureInfo.InvariantCulture, $"{cacheBar} {ch:F2}%\n死锁增量 {latest.DeadlockDelta}")
            : $"{cacheBar} N/A\n死锁增量 {latest.DeadlockDelta}";

        var rttBar = PgSparklineFormatter.FormatBuckets(metrics.RttTimeline.Buckets);
        var rttPeak = metrics.RttTimeline.Peak1h ?? raw.RttMs;
        var rttText = string.Create(CultureInfo.InvariantCulture, $"{rttBar} {raw.RttMs} ms\n1h 峰 {rttPeak:F0} ms");

        var walText = latest.WalMbPerMin is { } wal
            ? string.Create(CultureInfo.InvariantCulture, $"{wal:F2} MB/m")
            : "采集中";
        var tempText = latest.TempMbPerMin is { } tmp
            ? string.Create(CultureInfo.InvariantCulture, $"{tmp:F2} MB/m")
            : "采集中";

        string checkpointText;
        if (raw.CheckpointsTimed is null && raw.CheckpointsRequested is null)
        {
            checkpointText = "不可用";
        }
        else if (latest.RequestedCheckpointPercent is { } reqPct)
        {
            checkpointText = string.Create(CultureInfo.InvariantCulture, $"请求占比 {reqPct:F0}%\n定时 {raw.CheckpointsTimed ?? 0} / 请求 {raw.CheckpointsRequested ?? 0}");
        }
        else
        {
            checkpointText = $"定时 {raw.CheckpointsTimed ?? 0} / 请求 {raw.CheckpointsRequested ?? 0}\n周期内无新增";
        }

        var activityLine = activity is null
            ? "等待巡检"
            : $"慢查询 {activity.LongQueries.Count} · 长事务 {activity.IdleInTransactions.Count}\n锁等待 {activity.LockWaiters.Count}";

        var topSqlLine = FormatTopSqlField(activity);
        var maintLine = FormatMaintenanceField(maintenance);

        var fields = new List<PanelFieldSpec>(9)
        {
            new() { Name = "⚡ TPS 吞吐", Value = tpsText, Inline = true },
            new() { Name = "🎯 缓存命中", Value = cacheText, Inline = true },
            new() { Name = "📶 探活 RTT", Value = rttText, Inline = true },
            new() { Name = "🧱 WAL / 临时文件", Value = $"WAL {walText}\nTmp {tempText}", Inline = true },
            new() { Name = "💾 检查点 (PG17)", Value = checkpointText, Inline = true },
            new() { Name = "🔍 活动与锁", Value = activityLine, Inline = true },
            new() { Name = "📊 Top 慢 SQL", Value = topSqlLine, Inline = true },
            new() { Name = "🧹 维护 / XID 龄", Value = maintLine, Inline = true },
            new() { Name = "🔐 SSL / 备份", Value = $"{FormatCertField(cert)}\n{FormatBackupField(backup)}", Inline = true },
        };

        return (statusLevel, description, fields);
    }

    private static string FormatTopSqlField(PgActivitySnapshot? activity)
    {
        if (activity is null)
        {
            return "等待巡检";
        }

        if (!activity.StatStatementsAvailable)
        {
            return "扩展未启用";
        }

        if (activity.TopStatements.Count == 0)
        {
            return "暂无 SQL 统计";
        }

        var top = activity.TopStatements[0];
        var snippet = HealthProtoLimits.Truncate(top.QueryFingerprint, 44) ?? string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"均 {top.MeanExecMs:F1}ms × {PgSparklineFormatter.FormatCompactCount(top.Calls)}\n{snippet}");
    }

    private static string FormatMaintenanceField(PgMaintenanceSnapshot? maintenance)
    {
        if (maintenance is null)
        {
            return "等待巡检";
        }

        var xidText = PgSparklineFormatter.FormatCompactCount(maintenance.MaxXidAge);
        if (maintenance.TopDeadTables.Count == 0)
        {
            return $"XID {xidText}\n无明显死元组";
        }

        var top = maintenance.TopDeadTables[0];
        return string.Create(
            CultureInfo.InvariantCulture,
            $"XID {xidText}\n{HealthProtoLimits.Truncate(top.TableName, 18)}: {PgSparklineFormatter.FormatCompactCount(top.DeadTuples)} ({top.DeadRatio * 100:F0}%)");
    }

    private static string FormatCertField(SslCertStatusSnapshot? cert)
    {
        if (cert is null)
        {
            return "SSL 待检";
        }

        if (!cert.Enabled)
        {
            return "SSL 未启用";
        }

        if (!cert.Exists || cert.Error is not null || cert.DaysRemaining is null)
        {
            return "SSL 异常";
        }

        return string.Create(CultureInfo.InvariantCulture, $"SSL 余 {cert.DaysRemaining.Value:F0}d");
    }

    private static string FormatBackupField(BackupStatusSnapshot? backup)
    {
        if (backup is null)
        {
            return "备份 待检";
        }

        if (!backup.Enabled)
        {
            return "备份 未启用";
        }

        if (!backup.Healthy)
        {
            return backup.RemoteUploaded == false ? "备份 R2 异常" : "备份 异常";
        }

        if (backup.LatestSizeBytes is { } size)
        {
            var r2Tag = backup.RemoteUploaded == true ? " · R2✓" : string.Empty;
            return $"备份 {PgSparklineFormatter.FormatBytes(size)}{r2Tag}";
        }

        return backup.RemoteUploaded == true ? "备份 正常 · R2✓" : "备份 正常";
    }
}
