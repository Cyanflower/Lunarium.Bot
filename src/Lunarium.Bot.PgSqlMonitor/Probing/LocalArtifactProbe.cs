using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lunarium.Bot.PgSqlMonitor.Model;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.PgSqlMonitor.Probing;

/// <summary>本机备份文件、SSL 公钥证书与只读 systemd 状态探测端口。</summary>
internal interface ILocalArtifactProbe
{
    BackupStatusSnapshot CheckBackup(BackupCheckConfig config, DateTimeOffset now);

    SslCertStatusSnapshot CheckSslCertificate(SslCertCheckConfig config, DateTimeOffset now);

    Task<SystemdBriefStatus?> ProbeSystemdUnitAsync(string? unitName, CancellationToken cancellationToken);
}

internal sealed partial class LocalArtifactProbe : ILocalArtifactProbe
{
    private const string ShowProperties = "ActiveState,SubState,Result,NRestarts";
    private static readonly TimeSpan SystemctlTimeout = TimeSpan.FromSeconds(5);

    [GeneratedRegex(@"^[A-Za-z0-9@._-]+\.service$", RegexOptions.CultureInvariant)]
    private static partial Regex ServiceUnitRegex();

    [GeneratedRegex(@"^user@\d+\.service$", RegexOptions.CultureInvariant)]
    private static partial Regex UserManagerServiceRegex();

    internal static bool IsValidSystemdUnit(string? unit)
    {
        if (string.IsNullOrEmpty(unit) || unit.Length > HealthProtoLimits.MaxKeyLength)
        {
            return false;
        }

        return ServiceUnitRegex().IsMatch(unit) && !UserManagerServiceRegex().IsMatch(unit);
    }

    public BackupStatusSnapshot CheckBackup(BackupCheckConfig config, DateTimeOffset now)
    {
        if (!config.Enabled)
        {
            return new BackupStatusSnapshot(
                Enabled: false,
                Healthy: true,
                Summary: "未启用",
                LatestFileName: null,
                LatestModifiedAt: null,
                LatestSizeBytes: null);
        }

        if (string.IsNullOrWhiteSpace(config.Directory) || !Directory.Exists(config.Directory))
        {
            return new BackupStatusSnapshot(
                Enabled: true,
                Healthy: false,
                Summary: $"备份目录不存在: {config.Directory}",
                LatestFileName: null,
                LatestModifiedAt: null,
                LatestSizeBytes: null);
        }

        try
        {
            FileInfo? latest = null;
            foreach (var path in Directory.EnumerateFiles(config.Directory, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith('.')
                    || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".globals.sql", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new FileInfo(path);
                if (latest is null || info.LastWriteTimeUtc > latest.LastWriteTimeUtc)
                {
                    latest = info;
                }
            }

            if (latest is null)
            {
                return new BackupStatusSnapshot(
                    Enabled: true,
                    Healthy: false,
                    Summary: "备份目录为空，未发现有效备份文件",
                    LatestFileName: null,
                    LatestModifiedAt: null,
                    LatestSizeBytes: null);
            }

            var modifiedAt = new DateTimeOffset(latest.LastWriteTimeUtc, TimeSpan.Zero);
            var ageHours = (now - modifiedAt).TotalHours;

            if (latest.Length < config.MinSizeBytes)
            {
                return new BackupStatusSnapshot(
                    Enabled: true,
                    Healthy: false,
                    Summary: $"最新备份体积过小（{latest.Name}: {latest.Length} B < {config.MinSizeBytes} B）",
                    LatestFileName: latest.Name,
                    LatestModifiedAt: modifiedAt,
                    LatestSizeBytes: latest.Length);
            }

            if (ageHours > config.MaxAgeHours)
            {
                return new BackupStatusSnapshot(
                    Enabled: true,
                    Healthy: false,
                    Summary: $"最新备份已过期（{latest.Name}: 距今 {ageHours:F1}h > {config.MaxAgeHours}h）",
                    LatestFileName: latest.Name,
                    LatestModifiedAt: modifiedAt,
                    LatestSizeBytes: latest.Length);
            }

            var statusPath = !string.IsNullOrWhiteSpace(config.StatusFilePath)
                ? config.StatusFilePath.Trim()
                : Path.Combine(config.Directory, ".backup-status.json");

            var status = ReadBackupStatusFile(statusPath);
            if (!status.Exists)
            {
                if (config.RequireRemoteUpload)
                {
                    return new BackupStatusSnapshot(
                        Enabled: true,
                        Healthy: false,
                        Summary: "缺少备份状态文件（无法确认 R2 上传结果）",
                        LatestFileName: latest.Name,
                        LatestModifiedAt: modifiedAt,
                        LatestSizeBytes: latest.Length,
                        RemoteUploaded: false);
                }

                return new BackupStatusSnapshot(
                    Enabled: true,
                    Healthy: true,
                    Summary: $"正常（距今 {Math.Max(0, ageHours):F1}h）",
                    LatestFileName: latest.Name,
                    LatestModifiedAt: modifiedAt,
                    LatestSizeBytes: latest.Length);
            }

            if (status.ParseFailed)
            {
                return new BackupStatusSnapshot(
                    Enabled: true,
                    Healthy: false,
                    Summary: $"读取备份状态文件失败: {status.ReadError}",
                    LatestFileName: latest.Name,
                    LatestModifiedAt: modifiedAt,
                    LatestSizeBytes: latest.Length,
                    RemoteUploaded: false);
            }

            if (status.Success == false)
            {
                var stageText = string.IsNullOrWhiteSpace(status.Stage) ? "unknown" : status.Stage;
                var errText = string.IsNullOrWhiteSpace(status.StatusError) ? "未知错误" : status.StatusError;
                return new BackupStatusSnapshot(
                    Enabled: true,
                    Healthy: false,
                    Summary: $"最近一次备份失败（阶段 {stageText}）: {errText}",
                    LatestFileName: latest.Name,
                    LatestModifiedAt: modifiedAt,
                    LatestSizeBytes: latest.Length,
                    RemoteUploaded: status.R2Uploaded);
            }

            if (config.RequireRemoteUpload)
            {
                if (status.LastRunAt is not { } lastRunAt)
                {
                    return new BackupStatusSnapshot(
                        Enabled: true,
                        Healthy: false,
                        Summary: "备份状态文件缺少 lastRunAt 字段",
                        LatestFileName: latest.Name,
                        LatestModifiedAt: modifiedAt,
                        LatestSizeBytes: latest.Length,
                        RemoteUploaded: false);
                }

                var statusAgeHours = (now - lastRunAt).TotalHours;
                if (statusAgeHours > config.MaxAgeHours)
                {
                    return new BackupStatusSnapshot(
                        Enabled: true,
                        Healthy: false,
                        Summary: $"备份状态已过期（距今 {statusAgeHours:F1}h > {config.MaxAgeHours}h）",
                        LatestFileName: latest.Name,
                        LatestModifiedAt: modifiedAt,
                        LatestSizeBytes: latest.Length,
                        RemoteUploaded: status.R2Uploaded);
                }

                if (status.R2Uploaded != true)
                {
                    var reason = !string.IsNullOrWhiteSpace(status.StatusError)
                        ? status.StatusError
                        : (!string.IsNullOrWhiteSpace(status.Stage) ? status.Stage : "未标记完成");
                    return new BackupStatusSnapshot(
                        Enabled: true,
                        Healthy: false,
                        Summary: $"本地备份存在但 R2 上传未成功: {reason}",
                        LatestFileName: latest.Name,
                        LatestModifiedAt: modifiedAt,
                        LatestSizeBytes: latest.Length,
                        RemoteUploaded: false);
                }
            }

            var syncSuffix = status.R2Uploaded == true ? " · R2 已同步" : string.Empty;
            return new BackupStatusSnapshot(
                Enabled: true,
                Healthy: true,
                Summary: $"正常（距今 {Math.Max(0, ageHours):F1}h{syncSuffix}）",
                LatestFileName: latest.Name,
                LatestModifiedAt: modifiedAt,
                LatestSizeBytes: latest.Length,
                RemoteUploaded: status.R2Uploaded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BackupStatusSnapshot(
                Enabled: true,
                Healthy: false,
                Summary: $"读取备份目录失败: {ex.Message}",
                LatestFileName: null,
                LatestModifiedAt: null,
                LatestSizeBytes: null);
        }
    }

    public SslCertStatusSnapshot CheckSslCertificate(SslCertCheckConfig config, DateTimeOffset now)
    {
        if (!config.Enabled)
        {
            return new SslCertStatusSnapshot(
                Enabled: false,
                Exists: false,
                Subject: null,
                NotAfter: null,
                DaysRemaining: null,
                Error: null);
        }

        if (string.IsNullOrWhiteSpace(config.CertificatePath) || !File.Exists(config.CertificatePath))
        {
            return new SslCertStatusSnapshot(
                Enabled: true,
                Exists: false,
                Subject: null,
                NotAfter: null,
                DaysRemaining: null,
                Error: $"证书文件不存在: {config.CertificatePath}");
        }

        try
        {
            using var cert = X509CertificateLoader.LoadCertificateFromFile(config.CertificatePath);
            var notAfter = new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            var daysRemaining = (notAfter - now).TotalDays;
            return new SslCertStatusSnapshot(
                Enabled: true,
                Exists: true,
                Subject: cert.Subject,
                NotAfter: notAfter,
                DaysRemaining: daysRemaining,
                Error: null);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return new SslCertStatusSnapshot(
                Enabled: true,
                Exists: true,
                Subject: null,
                NotAfter: null,
                DaysRemaining: null,
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    public async Task<SystemdBriefStatus?> ProbeSystemdUnitAsync(string? unitName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(unitName))
        {
            return null;
        }

        var trimmed = unitName.Trim();
        if (!IsValidSystemdUnit(trimmed))
        {
            return null;
        }

        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "systemctl",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("--user");
            startInfo.ArgumentList.Add("show");
            startInfo.ArgumentList.Add(trimmed);
            startInfo.ArgumentList.Add($"--property={ShowProperties}");
            startInfo.ArgumentList.Add("--no-pager");

            process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(SystemctlTimeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            if (process.ExitCode != 0)
            {
                return null;
            }

            var stdout = await stdoutTask;
            return ParseShowOutput(trimmed, stdout);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            TryKill(process);
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static SystemdBriefStatus ParseShowOutput(string unitName, string stdout)
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            var eq = line.IndexOf('=');
            if (eq > 0)
            {
                props[line[..eq]] = line[(eq + 1)..].Trim();
            }
        }

        var restarts = props.TryGetValue("NRestarts", out var r) && int.TryParse(r, out var parsed) ? parsed : 0;
        return new SystemdBriefStatus(
            UnitName: unitName,
            ActiveState: props.GetValueOrDefault("ActiveState", "unknown"),
            SubState: props.GetValueOrDefault("SubState", "unknown"),
            Result: props.GetValueOrDefault("Result", "unknown"),
            NRestarts: restarts);
    }

    private static BackupStatusFileResult ReadBackupStatusFile(string path)
    {
        if (!File.Exists(path))
        {
            return new BackupStatusFileResult(false, false, null, null, null, null, null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new BackupStatusFileResult(true, true, "JSON 根节点不是对象", null, null, null, null, null);
            }

            DateTimeOffset? lastRunAt = null;
            if (root.TryGetProperty("lastRunAt", out var lastRunEl)
                && lastRunEl.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(lastRunEl.GetString(), out var parsedTime))
            {
                lastRunAt = parsedTime.ToUniversalTime();
            }

            bool? success = root.TryGetProperty("success", out var successEl)
                && successEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? successEl.GetBoolean()
                : null;

            var stage = root.TryGetProperty("stage", out var stageEl) && stageEl.ValueKind == JsonValueKind.String
                ? stageEl.GetString()
                : null;

            bool? r2Uploaded = root.TryGetProperty("r2Uploaded", out var r2El)
                && r2El.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? r2El.GetBoolean()
                : null;

            var statusError = root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                ? errEl.GetString()
                : null;

            return new BackupStatusFileResult(true, false, null, lastRunAt, success, stage, r2Uploaded, statusError);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new BackupStatusFileResult(true, true, ex.Message, null, null, null, null, null);
        }
    }

    private sealed record BackupStatusFileResult(
        bool Exists,
        bool ParseFailed,
        string? ReadError,
        DateTimeOffset? LastRunAt,
        bool? Success,
        string? Stage,
        bool? R2Uploaded,
        string? StatusError);

    private static void TryKill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }
}
