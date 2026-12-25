using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.Tests.TestSupport;

internal static class TestLoggers
{
    public static ILogger Create(string name = "HealthMonitorTest")
    {
        return new LoggerBuilder()
            .SetLoggerName($"{name}-{Guid.NewGuid():N}")
            .Build();
    }
}

internal static class TestPorts
{
    public static int GetFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}

internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(),
        $"lunarium-hm-test-{Guid.NewGuid():N}");

    public TempDirectory()
    {
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}

internal sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
{
    private DateTimeOffset _utcNow = initialUtcNow;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

    public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;
}

internal sealed class FakeLivenessChecker : IProcessLivenessChecker
{
    public HashSet<(int Pid, string BinName)> AliveProcesses { get; } = [];
    public Func<int, string, bool>? Predicate { get; set; }

    public bool IsSameProcessAlive(int pid, string expectedBinName)
    {
        if (Predicate is not null)
        {
            return Predicate(pid, expectedBinName);
        }

        return AliveProcesses.Contains((pid, expectedBinName));
    }
}

internal sealed class FakeOfflineProbe : IBotOfflineDiagnosticProbe
{
    public Func<string?, int, CancellationToken, Task<OfflineDiagnosticResult?>>? Handler { get; set; }
    public List<(string? Unit, int Pid)> Calls { get; } = [];

    public Task<OfflineDiagnosticResult?> ProbeAsync(
        string? systemdUnit,
        int pid,
        CancellationToken cancellationToken)
    {
        Calls.Add((systemdUnit, pid));
        return Handler is not null
            ? Handler(systemdUnit, pid, cancellationToken)
            : Task.FromResult<OfflineDiagnosticResult?>(null);
    }
}

internal sealed class RecordingAlertSink : IAlertSink
{
    public ConcurrentQueue<MonitorAlertEvent> Alerts { get; } = new();

    public Task PublishAsync(MonitorAlertEvent alert, CancellationToken cancellationToken)
    {
        Alerts.Enqueue(alert);
        return Task.CompletedTask;
    }

    public MonitorAlertEvent[] DrainAll()
    {
        var list = new List<MonitorAlertEvent>();
        while (Alerts.TryDequeue(out var alert))
        {
            list.Add(alert);
        }

        return list.ToArray();
    }
}

internal sealed class RecordingDashboardNotifier : IDashboardNotifier
{
    public ConcurrentQueue<string> DirtyBots { get; } = new();
    public int SystemDirtyCount;
    public int PanelsDirtyCount;

    public void MarkBotDirty(string botId) => DirtyBots.Enqueue(botId);

    public void MarkSystemDirty() => Interlocked.Increment(ref SystemDirtyCount);

    public void MarkPanelsDirty() => Interlocked.Increment(ref PanelsDirtyCount);
}

internal static class TestRegistryFactory
{
    public static DocumentStore<MonitorRegistryDocument> CreateStore(
        TempDirectory dir,
        string name = "MonitorRegistry")
    {
        return new DocumentStore<MonitorRegistryDocument>(
            documentName: name,
            typeInfo: HealthMonitorJson.Context.MonitorRegistryDocument,
            storageDirectory: dir.Path,
            logError: _ => { },
            allowCorruptRebuild: true);
    }
}
