using System.Globalization;
using System.Runtime.InteropServices;

namespace Lunarium.Bot.HealthMonitor.HostMetrics;

/// <summary>
/// Linux <c>/proc</c> 与 <c>/etc/os-release</c> 静态及动态系统指标探针（解析函数保持纯函数以便单测）。
/// </summary>
internal static class ProcProbe
{
    public static string GetOsVersion()
    {
        try
        {
            const string path = "/etc/os-release";
            if (File.Exists(path))
            {
                var parsed = ParseOsPrettyName(File.ReadAllText(path));
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch
        {
        }

        return RuntimeInformation.OSDescription;
    }

    public static string? ParseOsPrettyName(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("PRETTY_NAME=", StringComparison.OrdinalIgnoreCase))
            {
                var value = line.Split('=', 2)[1].Trim().Trim('"', '\'');
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        return null;
    }

    public static string GetKernelVersion()
    {
        try
        {
            const string path = "/proc/sys/kernel/osrelease";
            if (File.Exists(path))
            {
                var value = File.ReadAllText(path).Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }
        catch
        {
        }

        return Environment.OSVersion.Version.ToString();
    }

    public static string GetCpuModel()
    {
        try
        {
            const string path = "/proc/cpuinfo";
            if (File.Exists(path))
            {
                return ParseCpuModel(File.ReadAllText(path)) ?? "Unknown";
            }
        }
        catch
        {
        }

        return "Unknown";
    }

    public static string? ParseCpuModel(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        string? fallback = null;
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            var colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                continue;
            }

            var key = line[..colonIndex].Trim();
            var value = line[(colonIndex + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (string.Equals(key, "model name", StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }

            // ARM 上常见 "Model" / "Processor"，需跳过 x86 中 "processor : 0" 这类纯数字编号。
            if (fallback is null
                && (string.Equals(key, "Model", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "Processor", StringComparison.OrdinalIgnoreCase))
                && !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                fallback = value;
            }
        }

        return fallback;
    }

    public static CpuTicksSnapshot? TryReadCpuTicks()
    {
        try
        {
            const string path = "/proc/stat";
            if (!File.Exists(path))
            {
                return null;
            }

            return ParseCpuTicks(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 解析 <c>/proc/stat</c> 首行 <c>cpu user nice system idle iowait irq softirq steal</c>。
    /// 仅汇总前 8 项，不重复计入 <c>guest</c>/<c>guest_nice</c>。
    /// </summary>
    public static CpuTicksSnapshot? ParseCpuTicks(string procStatContent)
    {
        if (string.IsNullOrWhiteSpace(procStatContent))
        {
            return null;
        }

        foreach (var rawLine in procStatContent.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("cpu ", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5)
            {
                return null;
            }

            ulong total = 0;
            ulong idle = 0;
            var limit = Math.Min(9, parts.Length); // parts[0] 是 "cpu"，取最多 8 个数值项

            for (var i = 1; i < limit; i++)
            {
                if (!ulong.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                {
                    return null;
                }

                total += value;
                if (i is 4 or 5) // idle + iowait
                {
                    idle += value;
                }
            }

            return new CpuTicksSnapshot(total, idle);
        }

        return null;
    }

    /// <summary>根据两次 CPU Tick 差分计算总利用率（0–100%）；差值为 0 或计数回退时返回 <see langword="null"/>。</summary>
    public static double? ComputeCpuUsagePercent(CpuTicksSnapshot previous, CpuTicksSnapshot current)
    {
        if (current.Total < previous.Total || current.Idle < previous.Idle)
        {
            return null;
        }

        var totalDiff = current.Total - previous.Total;
        if (totalDiff == 0)
        {
            return null;
        }

        var idleDiff = current.Idle - previous.Idle;
        var busyDiff = totalDiff > idleDiff ? totalDiff - idleDiff : 0UL;
        return Math.Clamp(busyDiff * 100.0 / totalDiff, 0.0, 100.0);
    }

    public static LoadAvg? TryReadLoadAvg()
    {
        try
        {
            const string path = "/proc/loadavg";
            if (!File.Exists(path))
            {
                return null;
            }

            return ParseLoadAvg(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public static LoadAvg? ParseLoadAvg(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var parts = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return null;
        }

        if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var avg1)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var avg5)
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var avg15))
        {
            return new LoadAvg(avg1, avg5, avg15);
        }

        return null;
    }

    public static MemorySnapshot? TryReadMemorySnapshot()
    {
        try
        {
            const string path = "/proc/meminfo";
            if (!File.Exists(path))
            {
                return null;
            }

            return ParseMemInfo(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>单次解析 <c>/proc/meminfo</c>；缺失 <c>MemAvailable</c> 时回退至 <c>MemFree + Buffers + Cached + SReclaimable</c>。</summary>
    public static MemorySnapshot? ParseMemInfo(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        long memTotalKb = 0;
        long? memAvailableKb = null;
        long memFreeKb = 0;
        long buffersKb = 0;
        long cachedKb = 0;
        long sReclaimableKb = 0;
        long swapTotalKb = 0;
        long swapFreeKb = 0;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                continue;
            }

            var key = line[..colonIndex];
            var rest = line[(colonIndex + 1)..].TrimStart();
            var valuePart = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (valuePart.Length == 0 || !long.TryParse(valuePart[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
            {
                continue;
            }

            switch (key)
            {
                case "MemTotal":
                    memTotalKb = kb;
                    break;
                case "MemAvailable":
                    memAvailableKb = kb;
                    break;
                case "MemFree":
                    memFreeKb = kb;
                    break;
                case "Buffers":
                    buffersKb = kb;
                    break;
                case "Cached":
                    cachedKb = kb;
                    break;
                case "SReclaimable":
                    sReclaimableKb = kb;
                    break;
                case "SwapTotal":
                    swapTotalKb = kb;
                    break;
                case "SwapFree":
                    swapFreeKb = kb;
                    break;
            }
        }

        if (memTotalKb <= 0)
        {
            return null;
        }

        var memTotalMb = (int)(memTotalKb / 1024);
        var effectiveAvailableKb = memAvailableKb ?? (memFreeKb + buffersKb + cachedKb + sReclaimableKb);
        var memAvailableMb = Math.Clamp((int)(effectiveAvailableKb / 1024), 0, memTotalMb);
        var memUsedMb = Math.Max(0, memTotalMb - memAvailableMb);
        var memFreeMb = Math.Max(0, (int)(memFreeKb / 1024));
        var cachedMb = Math.Max(0, (int)((buffersKb + cachedKb) / 1024));

        var swapTotalMb = Math.Max(0, (int)(swapTotalKb / 1024));
        var swapFreeMb = Math.Clamp((int)(swapFreeKb / 1024), 0, swapTotalMb);
        var swapUsedMb = Math.Max(0, swapTotalMb - swapFreeMb);

        return new MemorySnapshot(memTotalMb, memAvailableMb, memUsedMb, memFreeMb, cachedMb, swapTotalMb, swapUsedMb);
    }

    public static DiskSnapshot? TryReadDiskSnapshot(string mountPath)
    {
        try
        {
            var normalizedMount = string.IsNullOrWhiteSpace(mountPath) ? "/" : mountPath.Trim();
            var drives = DriveInfo.GetDrives().Where(d => d.IsReady).ToArray();

            var target = drives.FirstOrDefault(d => string.Equals(d.Name, normalizedMount, StringComparison.Ordinal))
                ?? drives.FirstOrDefault(d => string.Equals(d.Name, "/", StringComparison.Ordinal));

            if (target is not null)
            {
                return BuildDiskSnapshot(target.Name, target.TotalSize, target.AvailableFreeSpace);
            }

            var fixedDrives = drives.Where(d => d.DriveType == DriveType.Fixed).ToArray();
            if (fixedDrives.Length == 0)
            {
                return null;
            }

            var totalBytes = fixedDrives.Sum(d => d.TotalSize);
            var availableBytes = fixedDrives.Sum(d => d.AvailableFreeSpace);
            return BuildDiskSnapshot(normalizedMount, totalBytes, availableBytes);
        }
        catch
        {
            return null;
        }
    }

    public static TimeSpan? TryReadSystemUptime()
    {
        try
        {
            const string path = "/proc/uptime";
            if (!File.Exists(path))
            {
                return null;
            }

            return ParseUptime(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public static TimeSpan? ParseUptime(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var parts = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return null;
        }

        if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 0
            && double.IsFinite(seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return null;
    }

    private static DiskSnapshot BuildDiskSnapshot(string mountPath, long totalBytes, long availableBytes)
    {
        const long bytesPerMb = 1024L * 1024L;
        var totalMb = (int)Math.Max(0, totalBytes / bytesPerMb);
        var availableMb = (int)Math.Clamp(availableBytes / bytesPerMb, 0, totalMb);
        var usedMb = Math.Max(0, totalMb - availableMb);
        return new DiskSnapshot(mountPath, totalMb, usedMb, availableMb);
    }
}
