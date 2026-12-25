using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
                if (name.StartsWith('.') || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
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

            return new BackupStatusSnapshot(
                Enabled: true,
                Healthy: true,
                Summary: $"正常（距今 {Math.Max(0, ageHours):F1}h）",
                LatestFileName: latest.Name,
                LatestModifiedAt: modifiedAt,
                LatestSizeBytes: latest.Length);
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
