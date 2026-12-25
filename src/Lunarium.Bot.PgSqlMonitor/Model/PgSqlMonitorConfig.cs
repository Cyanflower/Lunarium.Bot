using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.PgSqlMonitor.Probing;
using Lunarium.Logging;
using Npgsql;

namespace Lunarium.Bot.PgSqlMonitor.Model;

/// <summary><c>Lunarium.Bot.PgSqlMonitor</c> 主配置（对应 <c>appsettings.json</c>；所有密钥仅从密钥文件或环境变量读取）。</summary>
public sealed class PgSqlMonitorConfig : IValidatableObject
{
    public HealthConfig HealthConfig { get; set; } = new();
    public DatabaseConfig Database { get; set; } = new();
    public ScheduleConfig Schedule { get; set; } = new();
    public ThresholdsConfig Thresholds { get; set; } = new();
    public BackupCheckConfig BackupCheck { get; set; } = new();
    public SslCertCheckConfig SslCertCheck { get; set; } = new();
    public PanelConfig Panel { get; set; } = new();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var r in ConfigValidation.Check(HealthConfig, nameof(HealthConfig)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.Check(Database, nameof(Database)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.Check(Schedule, nameof(Schedule)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.Check(Thresholds, nameof(Thresholds)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.Check(BackupCheck, nameof(BackupCheck)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.Check(SslCertCheck, nameof(SslCertCheck)))
        {
            yield return r;
        }

        foreach (var r in ConfigValidation.Check(Panel, nameof(Panel)))
        {
            yield return r;
        }
    }
}

public sealed class DatabaseConfig : IValidatableObject
{
    public const string DefaultPasswordEnvVar = "PGSQL_MONITOR_PASSWORD";

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 52001;
    public string Database { get; set; } = "LunariumBot.NET.DB";
    public string Username { get; set; } = "pgsql_monitor_ro";
    public string? PasswordFile { get; set; }
    public string? PasswordEnvVar { get; set; } = DefaultPasswordEnvVar;
    public string SslMode { get; set; } = "Require";
    public int CommandTimeoutSeconds { get; set; } = 5;
    public int ConnectTimeoutSeconds { get; set; } = 5;
    public string? SystemdUnit { get; set; } = "LunariumBot.NET.DB.service";

    public string? ResolvePassword(ILogger? logger = null)
    {
        var envVar = string.IsNullOrWhiteSpace(PasswordEnvVar) ? DefaultPasswordEnvVar : PasswordEnvVar.Trim();
        return SecretFileReader.ReadSecret(PasswordFile, envVar, logger, "Database.PasswordFile");
    }

    public SslMode ParseSslMode()
    {
        if (Enum.TryParse<SslMode>(SslMode?.Trim(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        return Npgsql.SslMode.Require;
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Host))
        {
            yield return new ValidationResult("Host 不能为空", [nameof(Host)]);
        }

        if (Port is < 1 or > 65535)
        {
            yield return new ValidationResult($"Port 必须在 1..65535 之间，当前为 {Port}", [nameof(Port)]);
        }

        if (string.IsNullOrWhiteSpace(Database))
        {
            yield return new ValidationResult("Database 不能为空", [nameof(Database)]);
        }

        if (string.IsNullOrWhiteSpace(Username))
        {
            yield return new ValidationResult("Username 不能为空", [nameof(Username)]);
        }

        if (!Enum.TryParse<SslMode>(SslMode?.Trim(), ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
        {
            yield return new ValidationResult($"不支持的 SslMode: '{SslMode}'", [nameof(SslMode)]);
        }

        if (CommandTimeoutSeconds is < 1 or > 60)
        {
            yield return new ValidationResult("CommandTimeoutSeconds 必须在 1..60 之间", [nameof(CommandTimeoutSeconds)]);
        }

        if (ConnectTimeoutSeconds is < 1 or > 60)
        {
            yield return new ValidationResult("ConnectTimeoutSeconds 必须在 1..60 之间", [nameof(ConnectTimeoutSeconds)]);
        }

        if (!string.IsNullOrWhiteSpace(SystemdUnit)
            && !LocalArtifactProbe.IsValidSystemdUnit(SystemdUnit.Trim()))
        {
            yield return new ValidationResult($"非法的 systemd unit 名: '{SystemdUnit}'", [nameof(SystemdUnit)]);
        }
    }
}

public sealed class ScheduleConfig : IValidatableObject
{
    public int CoreMetricsIntervalSeconds { get; set; } = 60;
    public int ActivityCheckIntervalSeconds { get; set; } = 30;
    public int MaintenanceCheckIntervalMinutes { get; set; } = 15;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (CoreMetricsIntervalSeconds is < 10 or > 600)
        {
            yield return new ValidationResult("CoreMetricsIntervalSeconds 必须在 10..600 之间", [nameof(CoreMetricsIntervalSeconds)]);
        }

        if (ActivityCheckIntervalSeconds is < 10 or > 600)
        {
            yield return new ValidationResult("ActivityCheckIntervalSeconds 必须在 10..600 之间", [nameof(ActivityCheckIntervalSeconds)]);
        }

        if (MaintenanceCheckIntervalMinutes is < 1 or > 1440)
        {
            yield return new ValidationResult("MaintenanceCheckIntervalMinutes 必须在 1..1440 之间", [nameof(MaintenanceCheckIntervalMinutes)]);
        }
    }
}

public sealed class ThresholdsConfig : IValidatableObject
{
    public double ConnectionUsageWarnPercent { get; set; } = 70;
    public double ConnectionUsageErrorPercent { get; set; } = 85;
    public double CacheHitWarnPercent { get; set; } = 95;
    public double CacheHitErrorPercent { get; set; } = 90;
    public int RttWarnMs { get; set; } = 200;
    public int RttErrorMs { get; set; } = 1000;
    public int LongQueryWarnSeconds { get; set; } = 15;
    public int LongQueryErrorSeconds { get; set; } = 60;
    public int IdleInTxWarnSeconds { get; set; } = 60;
    public int IdleInTxErrorSeconds { get; set; } = 300;
    public int LockWaitWarnSeconds { get; set; } = 10;
    public int LockWaitErrorSeconds { get; set; } = 30;
    public double TempBytesPerMinWarnMb { get; set; } = 64;
    public double TempBytesPerMinErrorMb { get; set; } = 256;
    public long DeadTupleWarnCount { get; set; } = 50_000;
    public double DeadTupleWarnRatio { get; set; } = 0.25;
    public long XidAgeWarnCount { get; set; } = 500_000_000;
    public long XidAgeErrorCount { get; set; } = 1_000_000_000;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ConnectionUsageWarnPercent is <= 0 or > 100 || ConnectionUsageErrorPercent is <= 0 or > 100)
        {
            yield return new ValidationResult("连接数占比阈值必须在 (0, 100] 之间", [nameof(ConnectionUsageWarnPercent)]);
        }

        if (ConnectionUsageErrorPercent < ConnectionUsageWarnPercent)
        {
            yield return new ValidationResult("ConnectionUsageErrorPercent 不能小于 ConnectionUsageWarnPercent", [nameof(ConnectionUsageErrorPercent)]);
        }

        if (CacheHitWarnPercent is < 0 or > 100 || CacheHitErrorPercent is < 0 or > 100)
        {
            yield return new ValidationResult("缓存命中率阈值必须在 [0, 100] 之间", [nameof(CacheHitWarnPercent)]);
        }

        if (CacheHitErrorPercent > CacheHitWarnPercent)
        {
            yield return new ValidationResult("CacheHitErrorPercent 不能大于 CacheHitWarnPercent", [nameof(CacheHitErrorPercent)]);
        }

        if (RttWarnMs <= 0 || RttErrorMs < RttWarnMs)
        {
            yield return new ValidationResult("RTT 阈值必须 > 0 且 Error >= Warn", [nameof(RttWarnMs)]);
        }

        if (LongQueryWarnSeconds <= 0 || LongQueryErrorSeconds < LongQueryWarnSeconds)
        {
            yield return new ValidationResult("慢查询阈值必须 > 0 且 Error >= Warn", [nameof(LongQueryWarnSeconds)]);
        }

        if (IdleInTxWarnSeconds <= 0 || IdleInTxErrorSeconds < IdleInTxWarnSeconds)
        {
            yield return new ValidationResult("IdleInTx 阈值必须 > 0 且 Error >= Warn", [nameof(IdleInTxWarnSeconds)]);
        }

        if (LockWaitWarnSeconds <= 0 || LockWaitErrorSeconds < LockWaitWarnSeconds)
        {
            yield return new ValidationResult("锁等待阈值必须 > 0 且 Error >= Warn", [nameof(LockWaitWarnSeconds)]);
        }

        if (TempBytesPerMinWarnMb <= 0 || TempBytesPerMinErrorMb < TempBytesPerMinWarnMb)
        {
            yield return new ValidationResult("临时文件阈值必须 > 0 且 Error >= Warn", [nameof(TempBytesPerMinWarnMb)]);
        }

        if (DeadTupleWarnCount < 0 || DeadTupleWarnRatio is < 0 or > 1)
        {
            yield return new ValidationResult("DeadTuple 阈值非法", [nameof(DeadTupleWarnCount)]);
        }

        if (XidAgeWarnCount <= 0 || XidAgeErrorCount < XidAgeWarnCount)
        {
            yield return new ValidationResult("XID 龄阈值必须 > 0 且 Error >= Warn", [nameof(XidAgeWarnCount)]);
        }
    }
}

public sealed class BackupCheckConfig : IValidatableObject
{
    public bool Enabled { get; set; }
    public string Directory { get; set; } = "/opt/backups/postgres-LunariumBot.NET.DB";
    public string? StatusFilePath { get; set; }
    public bool RequireRemoteUpload { get; set; }
    public int MaxAgeHours { get; set; } = 26;
    public long MinSizeBytes { get; set; } = 1024;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(Directory))
        {
            yield return new ValidationResult("启用备份检查时 Directory 不能为空", [nameof(Directory)]);
        }

        if (MaxAgeHours is < 1 or > 720)
        {
            yield return new ValidationResult("MaxAgeHours 必须在 1..720 之间", [nameof(MaxAgeHours)]);
        }

        if (MinSizeBytes < 0)
        {
            yield return new ValidationResult("MinSizeBytes 不能为负数", [nameof(MinSizeBytes)]);
        }
    }
}

public sealed class SslCertCheckConfig : IValidatableObject
{
    public bool Enabled { get; set; } = true;
    public string CertificatePath { get; set; } = "/home/xxxx/services/Database/pg-ssl-certs/server.crt";
    public int WarnDaysBeforeExpiry { get; set; } = 30;
    public int ErrorDaysBeforeExpiry { get; set; } = 7;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(CertificatePath))
        {
            yield return new ValidationResult("启用证书检查时 CertificatePath 不能为空", [nameof(CertificatePath)]);
        }

        if (WarnDaysBeforeExpiry < 1 || ErrorDaysBeforeExpiry < 0 || ErrorDaysBeforeExpiry > WarnDaysBeforeExpiry)
        {
            yield return new ValidationResult("证书到期阈值非法（需 Warn >= 1 且 0 <= Error <= Warn）", [nameof(WarnDaysBeforeExpiry)]);
        }
    }
}

public sealed class PanelConfig : IValidatableObject
{
    public string PanelId { get; set; } = "pgsql-primary";
    public string Title { get; set; } = "🐘 PostgreSQL 性能与健康监控面板";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(PanelId))
        {
            yield return new ValidationResult("PanelId 不能为空", [nameof(PanelId)]);
        }

        if (string.IsNullOrWhiteSpace(Title))
        {
            yield return new ValidationResult("Title 不能为空", [nameof(Title)]);
        }
    }
}
