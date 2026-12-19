
namespace Lunarium.Bot.HealthMonitor.SystemMonitor;

public record SystemInfo
{
    public string OsVersion { get; init; } = "Unknown";
    public string KernelVersion { get; init; } = "Unknown";
    public string DotNetVersion { get; init; } = "Unknown";
    public string Cpu { get; init; } = "Unknown";
    public int CpuCount { get; init; }
    public int MemTotalMb { get; init; }
    public int SwapTotalMb { get; init; }
    public int StoreTotalMb { get; init; }
}

public readonly record struct Loadavg(int Avg1m, int Avg5m, int Avg15m);

public readonly record struct UsedMemoryMb(int Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct AvailableMemoryMb(int Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct FreeMemoryMb(int Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct CacheMemoryMb(int Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct UsedSwapMb(int Value)
{
    public override string ToString() => Value.ToString();
}


public readonly record struct UsedStoreMb(int Value)
{
    public override string ToString() => Value.ToString();
}