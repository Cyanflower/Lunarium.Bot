using System.Text.RegularExpressions;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.Framework.Health;

/// <summary>
/// Linux cgroup 与 systemd unit 名称校验/自动发现工具（仅做只读探查）。
/// </summary>
internal static partial class LinuxCgroupProbe
{
    [GeneratedRegex(@"^[A-Za-z0-9@._-]+\.service$", RegexOptions.CultureInvariant)]
    private static partial Regex ServiceUnitRegex();

    [GeneratedRegex(@"^user@\d+\.service$", RegexOptions.CultureInvariant)]
    private static partial Regex UserManagerServiceRegex();

    /// <summary>
    /// 校验字符串是否为合法的应用级 systemd <c>.service</c> unit 名（拒绝空白、路径/注入字符及 <c>user@&lt;uid&gt;.service</c>）。
    /// </summary>
    public static bool IsValidSystemdUnit(string? unit)
    {
        if (string.IsNullOrEmpty(unit) || unit.Length > HealthProtoLimits.MaxKeyLength)
        {
            return false;
        }

        return ServiceUnitRegex().IsMatch(unit) && !UserManagerServiceRegex().IsMatch(unit);
    }

    /// <summary>
    /// 在 Linux 上尝试从 <c>/proc/self/cgroup</c> 提取当前进程所属的应用级 systemd unit 名；
    /// 非 Linux 或非 systemd 运行环境返回 <see langword="null"/>。
    /// </summary>
    public static string? TryGetCurrentSystemdUnit()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            const string path = "/proc/self/cgroup";
            if (!File.Exists(path))
            {
                return null;
            }

            return ParseSystemdUnitFromCgroup(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 从 cgroup v1/v2 文本内容中解析末段（leaf segment）的应用级 <c>.service</c> 名称。
    /// </summary>
    public static string? ParseSystemdUnitFromCgroup(string content)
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

            if (IsValidSystemdUnit(leaf))
            {
                return leaf;
            }
        }

        return null;
    }
}
