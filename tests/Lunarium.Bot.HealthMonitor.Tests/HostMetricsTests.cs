using Lunarium.Bot.HealthMonitor.HostMetrics;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class HostMetricsTests
{
    private sealed class FakeSampler : IHostMetricsSampler
    {
        public SystemInfo Static { get; set; } = new()
        {
            OsVersion = "Ubuntu 24.04 LTS",
            KernelVersion = "6.8.0",
            DotNetVersion = ".NET 11.0",
            HostName = "test-host",
            Cpu = "Test CPU",
            CpuCount = 4,
            MemTotalMb = 4096,
            SwapTotalMb = 2048,
            DiskTotalMb = 40960,
            DiskMountPath = "/",
        };

        public Queue<CpuTicksSnapshot?> CpuQueue { get; } = new();
        public LoadAvg? Load { get; set; } = new LoadAvg(0.42, 0.35, 0.28);
        public Queue<MemorySnapshot?> MemoryQueue { get; } = new();
        public Queue<DiskSnapshot?> DiskQueue { get; } = new();
        public TimeSpan? Uptime { get; set; } = TimeSpan.FromHours(12);

        public SystemInfo ReadStaticInfo(string diskMountPath) => Static;
        public CpuTicksSnapshot? ReadCpuTicks() => CpuQueue.Count > 0 ? CpuQueue.Dequeue() : null;
        public LoadAvg? ReadLoadAvg() => Load;
        public MemorySnapshot? ReadMemory() => MemoryQueue.Count > 0 ? MemoryQueue.Dequeue() : null;
        public DiskSnapshot? ReadDisk(string mountPath) => DiskQueue.Count > 0 ? DiskQueue.Dequeue() : null;
        public TimeSpan? ReadUptime() => Uptime;
    }

    [Fact]
    public void ProcProbe_ParsesCpuTicksAndComputesDifferentialUsage()
    {
        const string stat1 = """
            cpu  100 10 20 800 50 5 5 10 99 88
            cpu0 50 5 10 400 25 2 3 5
            """;
        const string stat2 = """
            cpu  150 10 40 830 50 5 5 10 120 90
            """;

        var t1 = ProcProbe.ParseCpuTicks(stat1);
        var t2 = ProcProbe.ParseCpuTicks(stat2);

        Assert.NotNull(t1);
        Assert.NotNull(t2);
        // 仅汇总前 8 项（不重复计入 guest 99/88）
        Assert.Equal(1000UL, t1.Value.Total);
        Assert.Equal(850UL, t1.Value.Idle); // 800 + 50 (iowait)
        Assert.Equal(1100UL, t2.Value.Total);
        Assert.Equal(880UL, t2.Value.Idle);

        // totalDiff=100, idleDiff=30 -> busy=70%
        var pct = ProcProbe.ComputeCpuUsagePercent(t1.Value, t2.Value);
        Assert.NotNull(pct);
        Assert.Equal(70.0, pct.Value, precision: 3);

        // 零差值返回 null，回退返回 null
        Assert.Null(ProcProbe.ComputeCpuUsagePercent(t2.Value, t2.Value));
        Assert.Null(ProcProbe.ComputeCpuUsagePercent(t2.Value, t1.Value));
    }

    [Fact]
    public void ProcProbe_ParsesMemInfo_NormalAndWithoutMemAvailable()
    {
        const string normal = """
            MemTotal:       4194304 kB
            MemFree:        1048576 kB
            MemAvailable:   2097152 kB
            Buffers:         262144 kB
            Cached:          786432 kB
            SwapTotal:      2097152 kB
            SwapFree:       1048576 kB
            """;

        var parsed = ProcProbe.ParseMemInfo(normal);
        Assert.NotNull(parsed);
        Assert.Equal(4096, parsed.Value.MemTotalMb);
        Assert.Equal(2048, parsed.Value.MemAvailableMb);
        Assert.Equal(2048, parsed.Value.MemUsedMb);
        Assert.Equal(1024, parsed.Value.MemFreeMb);
        Assert.Equal(1024, parsed.Value.CachedMb);
        Assert.Equal(2048, parsed.Value.SwapTotalMb);
        Assert.Equal(1024, parsed.Value.SwapUsedMb);

        const string legacyNoAvailable = """
            MemTotal:       4194304 kB
            MemFree:         524288 kB
            Buffers:         262144 kB
            Cached:          262144 kB
            SReclaimable:    524288 kB
            SwapTotal:            0 kB
            SwapFree:             0 kB
            """;

        var fallback = ProcProbe.ParseMemInfo(legacyNoAvailable);
        Assert.NotNull(fallback);
        Assert.Equal(1536, fallback.Value.MemAvailableMb);
        Assert.Equal(2560, fallback.Value.MemUsedMb);
        Assert.Equal(0, fallback.Value.SwapTotalMb);
    }

    [Fact]
    public void ProcProbe_ParsesLoadAvgUptimeOsReleaseAndCpuModel()
    {
        var load = ProcProbe.ParseLoadAvg("0.42 1.35 2.08 1/234 5678\n");
        Assert.NotNull(load);
        Assert.Equal(0.42, load.Value.Avg1m, precision: 3);
        Assert.Equal(1.35, load.Value.Avg5m, precision: 3);
        Assert.Equal(2.08, load.Value.Avg15m, precision: 3);
        Assert.Null(ProcProbe.ParseLoadAvg("bad data"));

        var uptime = ProcProbe.ParseUptime("3661.50 10000.00\n");
        Assert.Equal(TimeSpan.FromSeconds(3661.5), uptime);
        Assert.Null(ProcProbe.ParseUptime("-5 0"));

        const string osRelease = """
            NAME="Ubuntu"
            PRETTY_NAME="Ubuntu 24.04.1 LTS"
            """;
        Assert.Equal("Ubuntu 24.04.1 LTS", ProcProbe.ParseOsPrettyName(osRelease));

        Assert.Equal(
            "Intel(R) Xeon(R) Gold",
            ProcProbe.ParseCpuModel("processor\t: 0\nmodel name\t: Intel(R) Xeon(R) Gold\n"));
        Assert.Equal(
            "ARMv8 Processor",
            ProcProbe.ParseCpuModel("Processor\t: ARMv8 Processor\n"));
    }

    [Fact]
    public void HostMetricsService_FirstSampleHasNullCpuAndEmptyHistoryBuckets()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero));
        var sampler = new FakeSampler();
        sampler.CpuQueue.Enqueue(new CpuTicksSnapshot(1000, 800));
        sampler.MemoryQueue.Enqueue(new MemorySnapshot(4096, 2048, 2048, 1024, 512, 2048, 256));
        sampler.DiskQueue.Enqueue(new DiskSnapshot("/", 40960, 20480, 20480));
        var dashboard = new RecordingDashboardNotifier();

        var service = new HostMetricsService(TestLoggers.Create(), sampler, dashboard, new MonitorOptions(), time);
        var first = service.SampleOnce();

        Assert.Null(first.CpuUsagePercent);
        var snapshot = service.GetSnapshot();
        Assert.Equal(1, snapshot.SampleCount);
        Assert.All(snapshot.CpuTimeline.Buckets, Assert.Null);
        Assert.Null(snapshot.CpuTimeline.Peak1h);

        // 最新内存值放在 [now] 格，其余 4 个历史桶均为空
        Assert.Null(snapshot.MemoryTimeline.Buckets[0]);
        Assert.Null(snapshot.MemoryTimeline.Buckets[1]);
        Assert.Null(snapshot.MemoryTimeline.Buckets[2]);
        Assert.Null(snapshot.MemoryTimeline.Buckets[3]);
        Assert.Equal(50.0, snapshot.MemoryTimeline.Buckets[4]!.Value, precision: 2);
        Assert.Equal(1, dashboard.SystemDirtyCount);
    }

    [Fact]
    public void BuildTimeline_UsesAverageForCpuAndMaxForMemorySwapDisk()
    {
        var now = new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero);
        var samples = new List<SystemSample>
        {
            // [60m] 桶 (age 50m, 55m)
            new(now.AddMinutes(-55), 20.0, null, new MemorySnapshot(1000, 800, 200, 0, 0, 1000, 100), new DiskSnapshot("/", 1000, 400, 600)),
            new(now.AddMinutes(-50), 80.0, null, new MemorySnapshot(1000, 100, 900, 0, 0, 1000, 700), new DiskSnapshot("/", 1000, 850, 150)),
            // [45m] 桶 (age 35m)
            new(now.AddMinutes(-35), 40.0, null, new MemorySnapshot(1000, 600, 400, 0, 0, 1000, 200), new DiskSnapshot("/", 1000, 500, 500)),
            // [30m] 桶故意留空
            // [15m] 桶 (age 10m, 5m)
            new(now.AddMinutes(-10), 10.0, null, new MemorySnapshot(1000, 500, 500, 0, 0, 1000, 100), new DiskSnapshot("/", 1000, 600, 400)),
            new(now.AddMinutes(-5), 30.0, null, new MemorySnapshot(1000, 300, 700, 0, 0, 1000, 300), new DiskSnapshot("/", 1000, 650, 350)),
            // [now] 格 (最新帧)
            new(now, 25.0, null, new MemorySnapshot(1000, 600, 400, 0, 0, 1000, 50), new DiskSnapshot("/", 1000, 550, 450)),
            // 超出 60m 窗口的样本应被忽略
            new(now.AddMinutes(-75), 99.0, null, new MemorySnapshot(1000, 10, 990, 0, 0, 1000, 990), new DiskSnapshot("/", 1000, 990, 10)),
        };

        var cpu = HostMetricsService.BuildTimeline(samples, now, s => s.CpuUsagePercent, TimelineAggregationMode.Average);
        Assert.Equal(50.0, cpu.Buckets[0]!.Value, precision: 2); // avg(20, 80)
        Assert.Equal(40.0, cpu.Buckets[1]!.Value, precision: 2);
        Assert.Null(cpu.Buckets[2]);
        Assert.Equal(20.0, cpu.Buckets[3]!.Value, precision: 2); // avg(10, 30)
        Assert.Equal(25.0, cpu.Buckets[4]!.Value, precision: 2);
        Assert.Equal(80.0, cpu.Peak1h!.Value, precision: 2); // 忽略 75m 前的 99%

        var mem = HostMetricsService.BuildTimeline(samples, now, s => s.MemoryUsagePercent, TimelineAggregationMode.Max);
        Assert.Equal(90.0, mem.Buckets[0]!.Value, precision: 2); // max(20, 90) 保留尖峰
        Assert.Equal(40.0, mem.Buckets[1]!.Value, precision: 2);
        Assert.Null(mem.Buckets[2]);
        Assert.Equal(70.0, mem.Buckets[3]!.Value, precision: 2); // max(50, 70)
        Assert.Equal(40.0, mem.Buckets[4]!.Value, precision: 2);
        Assert.Equal(90.0, mem.Peak1h!.Value, precision: 2);

        var swap = HostMetricsService.BuildTimeline(samples, now, s => s.SwapUsagePercent, TimelineAggregationMode.Max);
        Assert.Equal(70.0, swap.Buckets[0]!.Value, precision: 2);

        var disk = HostMetricsService.BuildTimeline(samples, now, s => s.DiskUsagePercent, TimelineAggregationMode.Max);
        Assert.Equal(85.0, disk.Buckets[0]!.Value, precision: 2);
    }
}
