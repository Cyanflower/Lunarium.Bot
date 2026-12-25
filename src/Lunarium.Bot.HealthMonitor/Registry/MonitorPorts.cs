using System.Diagnostics;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.Registry;

/// <summary>本机进程存活与身份核验端口（用于双开冲突检测，防止 PID 复用误判）。</summary>
public interface IProcessLivenessChecker
{
    bool IsSameProcessAlive(int pid, string expectedBinName);
}

/// <summary>基于 Linux <c>/proc</c> 的进程存活与命令行核验实现。</summary>
internal sealed class LinuxProcessLivenessChecker : IProcessLivenessChecker
{
    public bool IsSameProcessAlive(int pid, string expectedBinName)
    {
        if (pid <= 0)
        {
            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            var procDir = $"/proc/{pid}";
            if (!Directory.Exists(procDir))
            {
                return false;
            }

            try
            {
                if (IsZombieOrDead(procDir))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(expectedBinName))
                {
                    return true;
                }

                var cmdlinePath = Path.Combine(procDir, "cmdline");
                if (File.Exists(cmdlinePath))
                {
                    var cmdline = File.ReadAllText(cmdlinePath).Replace('\0', ' ');
                    if (!string.IsNullOrWhiteSpace(cmdline))
                    {
                        return cmdline.Contains(expectedBinName, StringComparison.OrdinalIgnoreCase);
                    }
                }

                var commPath = Path.Combine(procDir, "comm");
                if (File.Exists(commPath))
                {
                    var comm = File.ReadAllText(commPath).Trim();
                    if (!string.IsNullOrWhiteSpace(comm))
                    {
                        return expectedBinName.Contains(comm, StringComparison.OrdinalIgnoreCase)
                            || comm.Contains(expectedBinName, StringComparison.OrdinalIgnoreCase);
                    }
                }

                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                // 权限不足时退回 BCL 检查
            }
            catch (IOException)
            {
                return false;
            }
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsZombieOrDead(string procDir)
    {
        var statPath = Path.Combine(procDir, "stat");
        if (!File.Exists(statPath))
        {
            return true;
        }

        var stat = File.ReadAllText(statPath);
        var closeParenIndex = stat.LastIndexOf(')');
        if (closeParenIndex < 0)
        {
            return false;
        }

        for (var i = closeParenIndex + 1; i < stat.Length; i++)
        {
            if (char.IsWhiteSpace(stat[i]))
            {
                continue;
            }

            return stat[i] is 'Z' or 'X' or 'x';
        }

        return false;
    }
}

/// <summary>失联时只读诊断结果。</summary>
public sealed record OfflineDiagnosticResult(
    bool IsGracefulOperatorStop,
    string Summary,
    string? RecentLogs,
    IncidentSeverity RecommendedSeverity);

/// <summary>失联诊断探针端口（Phase 3 由 <c>SystemdProbe</c> 实现）。</summary>
public interface IBotOfflineDiagnosticProbe
{
    Task<OfflineDiagnosticResult?> ProbeAsync(string? systemdUnit, int pid, CancellationToken cancellationToken);
}

internal sealed class NullOfflineDiagnosticProbe : IBotOfflineDiagnosticProbe
{
    public Task<OfflineDiagnosticResult?> ProbeAsync(
        string? systemdUnit,
        int pid,
        CancellationToken cancellationToken) => Task.FromResult<OfflineDiagnosticResult?>(null);
}

/// <summary>告警输出端口（Phase 4 由 <c>AlertNotifier</c> 实现）。</summary>
public interface IAlertSink
{
    Task PublishAsync(MonitorAlertEvent alert, CancellationToken cancellationToken);
}

internal sealed class LoggingAlertSink(ILogger logger) : IAlertSink
{
    private readonly ILogger _logger = logger.ForContext("AlertSink");

    public Task PublishAsync(MonitorAlertEvent alert, CancellationToken cancellationToken)
    {
        if (alert.IsRecovery)
        {
            _logger.Info(
                "[恢复][P{Priority}] {BotId} {Kind}: {Title} | {Detail}",
                (int)alert.Severity,
                alert.BotId,
                alert.Kind,
                alert.Title,
                alert.Detail ?? string.Empty);
            return Task.CompletedTask;
        }

        switch (alert.Severity)
        {
            case IncidentSeverity.Critical:
                _logger.Critical(
                    "[告警][P0] {BotId} {Kind}: {Title} | {Detail}",
                    alert.BotId,
                    alert.Kind,
                    alert.Title,
                    alert.Detail ?? string.Empty);
                break;
            case IncidentSeverity.Error:
                _logger.Error(
                    "[告警][P1] {BotId} {Kind}: {Title} | {Detail}",
                    alert.BotId,
                    alert.Kind,
                    alert.Title,
                    alert.Detail ?? string.Empty);
                break;
            case IncidentSeverity.Warning:
                _logger.Warning(
                    "[告警][P2] {BotId} {Kind}: {Title} | {Detail}",
                    alert.BotId,
                    alert.Kind,
                    alert.Title,
                    alert.Detail ?? string.Empty);
                break;
            default:
                _logger.Info(
                    "[提示][P3] {BotId} {Kind}: {Title} | {Detail}",
                    alert.BotId,
                    alert.Kind,
                    alert.Title,
                    alert.Detail ?? string.Empty);
                break;
        }

        return Task.CompletedTask;
    }
}

/// <summary>展示板脏标记通知端口（Phase 4 由 <c>DashboardRenderer</c> 实现）。</summary>
public interface IDashboardNotifier
{
    void MarkBotDirty(string botId);
    void MarkSystemDirty();
    void MarkPanelsDirty();
}

internal sealed class NullDashboardNotifier : IDashboardNotifier
{
    public void MarkBotDirty(string botId)
    {
    }

    public void MarkSystemDirty()
    {
    }

    public void MarkPanelsDirty()
    {
    }
}
