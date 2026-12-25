using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.Probing;

/// <summary>外部只读命令执行结果。</summary>
internal sealed record CommandExecutionResult(
    bool Executed,
    bool TimedOut,
    int ExitCode,
    string StdOut,
    string StdErr);

/// <summary>只读子进程执行器端口（严禁拼接 shell 字符串，全部通过参数列表传递）。</summary>
internal interface ICommandRunner
{
    Task<CommandExecutionResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

internal sealed class ProcessCommandRunner : ICommandRunner
{
    public async Task<CommandExecutionResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return new CommandExecutionResult(false, false, -1, string.Empty, "无法启动子进程");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
                var stdout = await stdoutTask;
                var stderr = await stderrTask;
                return new CommandExecutionResult(true, false, process.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKillProcessTree(process);
                return new CommandExecutionResult(true, true, -1, string.Empty, $"命令执行超时（{timeout.TotalSeconds:F1}s）");
            }
        }
        catch (Win32Exception ex)
        {
            return new CommandExecutionResult(false, false, -1, string.Empty, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return new CommandExecutionResult(false, false, -1, string.Empty, ex.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }
}

/// <summary><c>systemctl --user show</c> 解析后的单元状态。</summary>
public sealed record SystemdUnitStatus(
    string UnitName,
    string ActiveState,
    string SubState,
    string Result,
    int ExecMainPid,
    int ExecMainStatus,
    int ExecMainCode,
    int NRestarts,
    string? ActiveEnterTimestamp,
    long? MemoryCurrentBytes);

/// <summary>供失联告警与「Systemd / 日志」按钮使用的完整诊断详情。</summary>
public sealed record BotDiagnosticDetail(
    bool IsSystemdManaged,
    string? UnitName,
    SystemdUnitStatus? UnitStatus,
    OfflineDiagnosticResult Diagnosis,
    string? RecentLogs);

/// <summary>
/// 用户级 systemd 只读诊断探针（严格使用 <c>systemctl --user</c> / <c>journalctl --user</c> 与白名单校验）。
/// 一期绝不执行重启/停止等变更命令。
/// </summary>
public sealed partial class SystemdProbe : IBotOfflineDiagnosticProbe
{
    public const int MaxLogLines = 15;
    public const int MaxLogChars = 1800;
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(5);

    private const string ShowProperties =
        "ActiveState,SubState,Result,ExecMainPID,ExecMainStatus,ExecMainCode,NRestarts,ActiveEnterTimestamp,MemoryCurrent";

    private readonly ILogger _logger;
    private readonly ICommandRunner _commandRunner;
    private readonly IProcessLivenessChecker _livenessChecker;
    private readonly TimeSpan _commandTimeout;

    [GeneratedRegex(@"^[A-Za-z0-9@._-]+\.service$", RegexOptions.CultureInvariant)]
    private static partial Regex ServiceUnitRegex();

    [GeneratedRegex(@"^user@\d+\.service$", RegexOptions.CultureInvariant)]
    private static partial Regex UserManagerServiceRegex();

    internal SystemdProbe(
        ILogger logger,
        ICommandRunner commandRunner,
        IProcessLivenessChecker livenessChecker,
        TimeSpan? commandTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentNullException.ThrowIfNull(livenessChecker);

        _logger = logger.ForContext("SystemdProbe");
        _commandRunner = commandRunner;
        _livenessChecker = livenessChecker;
        _commandTimeout = commandTimeout is { } t && t > TimeSpan.Zero ? t : DefaultCommandTimeout;
    }

    /// <summary>校验 unit 名是否为安全的应用级 <c>.service</c>（拒绝路径/注入字符与 <c>user@&lt;uid&gt;.service</c>）。</summary>
    public static bool IsValidUnitName(string? unit)
    {
        if (string.IsNullOrEmpty(unit) || unit.Length > HealthProtoLimits.MaxKeyLength)
        {
            return false;
        }

        return ServiceUnitRegex().IsMatch(unit) && !UserManagerServiceRegex().IsMatch(unit);
    }

    /// <summary>从 cgroup v1/v2 文本解析末段应用级 <c>.service</c> 名称。</summary>
    public static string? ParseUnitFromCgroup(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split(':', 3);
            if (parts.Length != 3)
            {
                continue;
            }

            var cgroupPath = parts[2].Trim().TrimEnd('/');
            if (cgroupPath.Length == 0)
            {
                continue;
            }

            var lastSlash = cgroupPath.LastIndexOf('/');
            var leaf = lastSlash >= 0 ? cgroupPath[(lastSlash + 1)..] : cgroupPath;
            if (IsValidUnitName(leaf))
            {
                return leaf;
            }
        }

        return null;
    }

    /// <summary>在 Linux 上尝试从 <c>/proc/{pid}/cgroup</c> 发现 unit 名。</summary>
    public static string? TryDiscoverUnitByPid(int pid)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0)
        {
            return null;
        }

        try
        {
            var path = $"/proc/{pid}/cgroup";
            return File.Exists(path) ? ParseUnitFromCgroup(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>解析 <c>systemctl --user show</c> 的键值对输出。</summary>
    public static SystemdUnitStatus ParseSystemctlShow(string unitName, string stdout)
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            foreach (var rawLine in stdout.Split('\n'))
            {
                var line = rawLine.Trim();
                var eq = line.IndexOf('=');
                if (eq > 0)
                {
                    props[line[..eq]] = line[(eq + 1)..];
                }
            }
        }

        return new SystemdUnitStatus(
            UnitName: unitName,
            ActiveState: GetProp(props, "ActiveState", "unknown"),
            SubState: GetProp(props, "SubState", "unknown"),
            Result: GetProp(props, "Result", "unknown"),
            ExecMainPid: ParseIntProp(props, "ExecMainPID"),
            ExecMainStatus: ParseIntProp(props, "ExecMainStatus"),
            ExecMainCode: ParseIntProp(props, "ExecMainCode"),
            NRestarts: ParseIntProp(props, "NRestarts"),
            ActiveEnterTimestamp: GetOptionalProp(props, "ActiveEnterTimestamp"),
            MemoryCurrentBytes: ParseOptionalLongProp(props, "MemoryCurrent"));
    }

    /// <summary>按 unit 状态归纳 4 类根因与推荐告警等级。</summary>
    public static OfflineDiagnosticResult DiagnoseUnit(SystemdUnitStatus status, string? recentLogs)
    {
        var active = status.ActiveState;
        var sub = status.SubState;
        var result = status.Result;

        if (string.Equals(result, "oom-kill", StringComparison.OrdinalIgnoreCase))
        {
            return new OfflineDiagnosticResult(
                IsGracefulOperatorStop: false,
                Summary: $"疑似 OOM 被内核强杀（Active={active}/{sub}, Result={result}, NRestarts={status.NRestarts}）",
                RecentLogs: recentLogs,
                RecommendedSeverity: IncidentSeverity.Critical);
        }

        if (string.Equals(active, "activating", StringComparison.OrdinalIgnoreCase)
            || string.Equals(active, "failed", StringComparison.OrdinalIgnoreCase)
            || (status.NRestarts > 0 && !string.Equals(active, "active", StringComparison.OrdinalIgnoreCase)))
        {
            return new OfflineDiagnosticResult(
                IsGracefulOperatorStop: false,
                Summary: $"崩溃或重启循环（Active={active}/{sub}, Result={result}, ExitStatus={status.ExecMainStatus}, NRestarts={status.NRestarts}）",
                RecentLogs: recentLogs,
                RecommendedSeverity: IncidentSeverity.Critical);
        }

        if (string.Equals(active, "inactive", StringComparison.OrdinalIgnoreCase)
            && string.Equals(result, "success", StringComparison.OrdinalIgnoreCase))
        {
            return new OfflineDiagnosticResult(
                IsGracefulOperatorStop: true,
                Summary: $"systemd 单元正常停服（Active={active}/{sub}, Result={result}）",
                RecentLogs: recentLogs,
                RecommendedSeverity: IncidentSeverity.Info);
        }

        if (string.Equals(active, "active", StringComparison.OrdinalIgnoreCase)
            && string.Equals(sub, "running", StringComparison.OrdinalIgnoreCase))
        {
            return new OfflineDiagnosticResult(
                IsGracefulOperatorStop: false,
                Summary: $"进程存活但心跳中断，疑似假死或死锁（Active={active}/{sub}, PID={status.ExecMainPid}, NRestarts={status.NRestarts}）",
                RecentLogs: recentLogs,
                RecommendedSeverity: IncidentSeverity.Critical);
        }

        return new OfflineDiagnosticResult(
            IsGracefulOperatorStop: false,
            Summary: $"systemd 状态异常（Active={active}/{sub}, Result={result}, ExitStatus={status.ExecMainStatus}, NRestarts={status.NRestarts}）",
            RecentLogs: recentLogs,
            RecommendedSeverity: IncidentSeverity.Error);
    }

    /// <summary>截断 journal 日志至末尾 <paramref name="maxLines"/> 行且总字符数不超过 <paramref name="maxChars"/>。</summary>
    public static string? TruncateLogs(string? rawLogs, int maxLines = MaxLogLines, int maxChars = MaxLogChars)
    {
        if (string.IsNullOrWhiteSpace(rawLogs))
        {
            return null;
        }

        var normalized = rawLogs.Replace("\r\n", "\n").TrimEnd('\n');
        var lines = normalized.Split('\n');
        if (maxLines > 0 && lines.Length > maxLines)
        {
            lines = lines[^maxLines..];
        }

        var joined = string.Join('\n', lines);
        if (maxChars <= 0)
        {
            return string.Empty;
        }

        if (joined.Length <= maxChars)
        {
            return joined;
        }

        const string prefix = "…\n";
        if (maxChars <= prefix.Length)
        {
            return joined[^maxChars..];
        }

        var keep = maxChars - prefix.Length;
        return prefix + joined[^keep..];
    }

    public async Task<OfflineDiagnosticResult?> ProbeAsync(
        string? systemdUnit,
        int pid,
        CancellationToken cancellationToken)
    {
        var detail = await InspectDetailAsync(systemdUnit, pid, expectedBinName: null, cancellationToken);
        return detail.Diagnosis;
    }

    /// <summary>执行完整只读诊断（含 <c>systemctl --user show</c> 与末尾 15 行日志），非 systemd 环境自动降级至 PID 存活检测。</summary>
    public async Task<BotDiagnosticDetail> InspectDetailAsync(
        string? systemdUnit,
        int pid,
        string? expectedBinName,
        CancellationToken cancellationToken)
    {
        string? resolvedUnit = null;
        if (!string.IsNullOrWhiteSpace(systemdUnit))
        {
            var trimmed = systemdUnit.Trim();
            if (!IsValidUnitName(trimmed))
            {
                _logger.Warning("拒绝非法 systemd unit 名（白名单拦截）: Unit={Unit}", trimmed);
                var rejected = DiagnoseNonSystemd(pid, expectedBinName, $"unit 名 '{trimmed}' 未通过安全白名单校验，已跳过 systemd 探查");
                return new BotDiagnosticDetail(false, null, null, rejected, null);
            }

            resolvedUnit = trimmed;
        }
        else
        {
            resolvedUnit = TryDiscoverUnitByPid(pid);
        }

        if (resolvedUnit is null)
        {
            var fallback = DiagnoseNonSystemd(pid, expectedBinName, "非 systemd 托管进程");
            return new BotDiagnosticDetail(false, null, null, fallback, null);
        }

        var showArgs = new[]
        {
            "--user",
            "show",
            resolvedUnit,
            $"--property={ShowProperties}",
            "--no-pager",
        };

        var showResult = await _commandRunner.RunAsync("systemctl", showArgs, _commandTimeout, cancellationToken);
        if (!showResult.Executed || showResult.TimedOut || showResult.ExitCode != 0)
        {
            var reason = !showResult.Executed
                ? $"systemctl 不可用（{showResult.StdErr}）"
                : showResult.TimedOut
                    ? $"systemctl 执行超时（{_commandTimeout.TotalSeconds:F0}s）"
                    : $"systemctl 返回退出码 {showResult.ExitCode}（{showResult.StdErr.Trim()}）";

            var degraded = DiagnoseNonSystemd(pid, expectedBinName, reason);
            return new BotDiagnosticDetail(false, resolvedUnit, null, degraded, null);
        }

        var status = ParseSystemctlShow(resolvedUnit, showResult.StdOut);

        string? recentLogs = null;
        var journalArgs = new[]
        {
            "--user",
            "-u",
            resolvedUnit,
            "-n",
            MaxLogLines.ToString(CultureInfo.InvariantCulture),
            "--no-pager",
            "-o",
            "short-iso",
        };

        var journalResult = await _commandRunner.RunAsync("journalctl", journalArgs, _commandTimeout, cancellationToken);
        if (journalResult.Executed && !journalResult.TimedOut && journalResult.ExitCode == 0)
        {
            recentLogs = TruncateLogs(journalResult.StdOut, MaxLogLines, MaxLogChars);
        }

        var diagnosis = DiagnoseUnit(status, recentLogs);
        return new BotDiagnosticDetail(true, resolvedUnit, status, diagnosis, recentLogs);
    }

    private OfflineDiagnosticResult DiagnoseNonSystemd(int pid, string? expectedBinName, string prefix)
    {
        var alive = pid > 0 && _livenessChecker.IsSameProcessAlive(pid, expectedBinName ?? string.Empty);
        var summary = alive
            ? $"{prefix}；PID={pid} 仍存活但心跳中断（疑似假死或网络阻塞）"
            : pid > 0
                ? $"{prefix}；PID={pid} 已退出"
                : $"{prefix}；无有效 PID 信息";

        return new OfflineDiagnosticResult(
            IsGracefulOperatorStop: false,
            Summary: summary,
            RecentLogs: null,
            RecommendedSeverity: IncidentSeverity.Critical);
    }

    private static string GetProp(IReadOnlyDictionary<string, string> props, string key, string fallback) =>
        props.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    private static string? GetOptionalProp(IReadOnlyDictionary<string, string> props, string key) =>
        props.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) && !string.Equals(value.Trim(), "[not set]", StringComparison.OrdinalIgnoreCase)
            ? value.Trim()
            : null;

    private static int ParseIntProp(IReadOnlyDictionary<string, string> props, string key) =>
        props.TryGetValue(key, out var value) && int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static long? ParseOptionalLongProp(IReadOnlyDictionary<string, string> props, string key)
    {
        if (!props.TryGetValue(key, out var value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "[not set]", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
