using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Lunarium.Bot.HealthMonitor.SystemMonitor;

public static class ProcProbe
{
    /// <summary>
    /// 获取发型版名称（如 Ubuntu 22.04 LTS），若失败则回退到 OSDescription
    /// </summary>
    public static string GetOsVersion()
    {
        try
        {
            if (File.Exists("/etc/os-release"))
            {
                foreach (var line in File.ReadLines("/etc/os-release"))
                {
                    if (line.StartsWith("PRETTY_NAME=", StringComparison.OrdinalIgnoreCase))
                    {
                        return line.Split('=', 2)[1].Trim('\"', '\'');
                    }
                }
            }
        }
        catch { }

        return RuntimeInformation.OSDescription;
    }

    /// <summary>
    /// 获取内核版本，直接读取 /proc/sys/kernel/osrelease（如 5.15.0-88-generic）
    /// </summary>
    public static string GetKernelVersion()
    {
        try
        {
            const string path = "/proc/sys/kernel/osrelease";
            if (File.Exists(path))
            {
                return File.ReadAllText(path).Trim();
            }
        }
        catch { }

        return Environment.OSVersion.Version.ToString();
    }

    /// <summary>
    /// 从 /proc/cpuinfo 获取 CPU 型号（兼顾 x86_64 与 ARM）
    /// </summary>
    public static string GetCpuModel()
    {
        try
        {
            const string path = "/proc/cpuinfo";
            if (File.Exists(path))
            {
                foreach (var line in File.ReadLines(path))
                {
                    // x86_64 通常为 "model name"，ARM 架构有时为 "Model" 或 "Processor"
                    if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("Processor", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("Model", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = line.Split(':', 2);
                        if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                        {
                            return parts[1].Trim();
                        }
                    }
                }
            }
        }
        catch { }

        return "Unknown";
    }

    /// <summary>
    /// 从 /proc/meminfo 读取物理内存总量并转换为 MB
    /// </summary>
    public static int GetMemoryTotalMb()
    {
        return ReadMemInfoMb("MemTotal:");
    }

    /// <summary>
    /// 从 /proc/meminfo 读取 Swap 总量并转换为 MB
    /// </summary>
    public static int GetSwapTotalMb()
    {
        return ReadMemInfoMb("SwapTotal:");
    }

    /// <summary>
    /// 从 /proc/meminfo 读取物理内存和 Swap 总量并转换为 MB
    /// </summary>
    public static (int MemTotalMb, int SwapTotalMb) GetMemoryAndSwap()
    {
        return (GetMemoryTotalMb(), GetSwapTotalMb());
    }

    /// <summary>
    /// 读取 /proc/meminfo 中指定字段（如 MemTotal:）并转换为 MB
    /// </summary>
    private static int ReadMemInfoMb(string key)
    {
        try
        {
            const string path = "/proc/meminfo";
            if (File.Exists(path))
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    {
                        // 典型行格式: "MemTotal:       16284764 kB"
                        var parts = line.Split(':', StringSplitOptions.TrimEntries);
                        if (parts.Length == 2)
                        {
                            var numStr = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                            if (long.TryParse(numStr, out long kb))
                            {
                                return (int)(kb / 1024);
                            }
                        }
                        break;
                    }
                }
            }
        }
        catch { }

        return 0;
    }

    /// <summary>
    /// 获取根分区 (/) 的总磁盘容量（MB）
    /// </summary>
    public static int GetTotalStorageMb()
    {
        try
        {
            // 在 Linux 下通常优先取根挂载点 "/" 的容量
            var rootDrive = DriveInfo.GetDrives()
                .FirstOrDefault(d => d.IsReady && d.Name == "/");

            if (rootDrive != null)
            {
                return (int)(rootDrive.TotalSize / (1024 * 1024));
            }

            // 回退策略：累加所有 Fixed 类型的磁盘
            long totalBytes = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
                .Sum(d => d.TotalSize);

            return (int)(totalBytes / (1024 * 1024));
        }
        catch
        {
            return 0;
        }
    }
}