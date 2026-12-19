using System.Runtime.InteropServices;

using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.SystemMonitor;

public class SystemInfoService
{
    public SystemInfoService(ILogger logger)
    {

    }

    public SystemInfo GetSystemInfo()
    {
        return new SystemInfo
        {
            OsVersion = ProcProbe.GetOsVersion(),
            KernelVersion = ProcProbe.GetKernelVersion(),
            DotNetVersion = RuntimeInformation.FrameworkDescription,
            Cpu = ProcProbe.GetCpuModel(),
            CpuCount = Environment.ProcessorCount,
            MemTotalMb = ProcProbe.GetMemoryTotalMb(),
            SwapTotalMb = ProcProbe.GetSwapTotalMb(),
            StoreTotalMb = ProcProbe.GetTotalStorageMb()
        };
    }
    
    
}