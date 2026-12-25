using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class HealthEvaluatorTests
{
    private static async Task<(BotRegistryService Registry, HealthEvaluator Evaluator, FakeTimeProvider Time, FakeOfflineProbe Probe, RecordingAlertSink Alerts, string RunId)> CreateHarnessAsync(
        TempDirectory dir,
        MonitorOptions? options = null)
    {
        var opts = options ?? new MonitorOptions
        {
            HeartbeatIntervalSeconds = 15,
            HeartbeatTimeoutSeconds = 45,
            ShutdownGraceSeconds = 90,
            IncidentDedupeMinutes = 10,
            EnableSystemdProbe = true,
        };
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero));
        var probe = new FakeOfflineProbe();
        var alerts = new RecordingAlertSink();
        var dashboard = new RecordingDashboardNotifier();
        var store = TestRegistryFactory.CreateStore(dir, $"Eval-{Guid.NewGuid():N}");
        var registry = new BotRegistryService(
            TestLoggers.Create(),
            store,
            opts,
            new FakeLivenessChecker(),
            alerts,
            dashboard,
            time);
        var evaluator = new HealthEvaluator(
            TestLoggers.Create(),
            registry,
            probe,
            dashboard,
            opts,
            time);

        var reg = await registry.HandleRegisterAsync(new BotRegisterRequest
        {
            BotId = "Bot1",
            BinName = "Bot1",
            Version = "v1",
            StartupId = "s-1",
            Pid = 1111,
            StartedAt = time.GetUtcNow(),
            SystemdUnit = "lunariumbot-1.service",
        });

        return (registry, evaluator, time, probe, alerts, reg.AllocRunId);
    }

    [Fact]
    public async Task HeartbeatTimeout_AlertsOnce_AndRecoversOnHeartbeat()
    {
        using var dir = new TempDirectory();
        var (registry, evaluator, time, probe, alerts, runId) = await CreateHarnessAsync(dir);
        probe.Handler = (_, _, _) => Task.FromResult<OfflineDiagnosticResult?>(
            new OfflineDiagnosticResult(false, "active (running) 但无心跳", null, IncidentSeverity.Critical));

        // 未超阈值不告警
        time.Advance(TimeSpan.FromSeconds(40));
        await evaluator.EvaluateOnceAsync();
        Assert.Empty(alerts.DrainAll());

        // 超阈值转 Offline 并告警一次
        time.Advance(TimeSpan.FromSeconds(10));
        await evaluator.EvaluateOnceAsync();
        var offlineAlert = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.BotOffline, offlineAlert.Kind);
        Assert.Equal(IncidentSeverity.Critical, offlineAlert.Severity);
        Assert.Contains("active (running)", offlineAlert.Detail);

        // 持续失联不重复告警
        time.Advance(TimeSpan.FromSeconds(60));
        await evaluator.EvaluateOnceAsync();
        Assert.Empty(alerts.DrainAll());

        // 恢复心跳后旧 RunId 失效（离线提交时已移除映射），重注册后发出恢复通知
        var reReg = await registry.HandleRegisterAsync(new BotRegisterRequest
        {
            BotId = "Bot1",
            BinName = "Bot1",
            Version = "v2",
            StartupId = "s-2",
            Pid = 2222,
            StartedAt = time.GetUtcNow(),
        });
        Assert.True(reReg.Success);
        Assert.NotEqual(runId, reReg.AllocRunId);

        var recoveryAlert = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.BotRecovered, recoveryAlert.Kind);
        Assert.True(recoveryAlert.IsRecovery);
        Assert.NotNull(recoveryAlert.DowntimeDuration);
    }

    [Fact]
    public async Task ShutdownGrace_SilentlyRecoversWithinWindow_AndAlertsAfterTimeout()
    {
        using var dir = new TempDirectory();
        var (registry, evaluator, time, _, alerts, runId) = await CreateHarnessAsync(dir);

        await registry.HandleShutdownAsync(new BotShutdownRequest
        {
            RunId = runId,
            Reason = "发版",
            SentAt = time.GetUtcNow(),
        });

        // 宽限期内不告警
        time.Advance(TimeSpan.FromSeconds(60));
        await evaluator.EvaluateOnceAsync();
        Assert.Empty(alerts.DrainAll());

        // 宽限期内新实例上线：静默恢复
        var reReg = await registry.HandleRegisterAsync(new BotRegisterRequest
        {
            BotId = "Bot1",
            BinName = "Bot1",
            Version = "v2",
            StartupId = "s-2",
            Pid = 2222,
            StartedAt = time.GetUtcNow(),
        });
        Assert.True(reReg.Success);
        Assert.Empty(alerts.DrainAll());

        // 再次优雅停机并超过 90s 宽限期 → 转 Offline 告警
        await registry.HandleShutdownAsync(new BotShutdownRequest
        {
            RunId = reReg.AllocRunId,
            Reason = "停机维护",
            SentAt = time.GetUtcNow(),
        });
        time.Advance(TimeSpan.FromSeconds(95));
        await evaluator.EvaluateOnceAsync();

        var offline = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.BotOffline, offline.Kind);
    }

    [Fact]
    public async Task GracefulOperatorStopProbe_TransitionsToStoppedWithInfoSeverity()
    {
        using var dir = new TempDirectory();
        var (registry, evaluator, time, probe, alerts, _) = await CreateHarnessAsync(dir);
        probe.Handler = (_, _, _) => Task.FromResult<OfflineDiagnosticResult?>(
            new OfflineDiagnosticResult(true, "inactive (success) 人工停服", null, IncidentSeverity.Info));

        time.Advance(TimeSpan.FromSeconds(50));
        await evaluator.EvaluateOnceAsync();

        var alert = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.BotStoppedByOperator, alert.Kind);
        Assert.Equal(IncidentSeverity.Info, alert.Severity);
        Assert.True(registry.TryGetSnapshot("Bot1", out var snap));
        Assert.Equal(BotHealthStatus.Stopped, snap.Status);
    }

    [Fact]
    public async Task JobStuckMissedAndFailure_AlertDedupeAndRecoverCorrectly()
    {
        using var dir = new TempDirectory();
        var (registry, evaluator, time, _, alerts, runId) = await CreateHarnessAsync(dir);

        // 1. Job 卡死 → 恢复
        await registry.HandleJobStartAsync(new JobStartRequest
        {
            RunId = runId,
            JobId = "job-a",
            ExecId = "e-1",
            DisplayName = "任务 A",
            StartedAt = time.GetUtcNow(),
            DeadlineAt = time.GetUtcNow().AddSeconds(10),
            GracePeriodSeconds = 5,
        });

        // 同时持续发心跳保持 Bot 在线
        time.Advance(TimeSpan.FromSeconds(20));
        await registry.HandleHeartbeatAsync(new HeartbeatRequest { RunId = runId, ConnectionState = "Connected", SentAt = time.GetUtcNow() });
        await evaluator.EvaluateOnceAsync();

        var stuck = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.JobStuck, stuck.Kind);
        Assert.Contains("**ExecId**: `e-1`", stuck.Detail);
        Assert.Contains("**截止时间**: <t:", stuck.Detail);
        Assert.Contains("| <t:", stuck.Detail);
        Assert.Contains("\n**宽限**: `5s`", stuck.Detail);
        Assert.True(registry.TryGetSnapshot("Bot1", out var degradedSnap));
        Assert.Equal(BotHealthStatus.Degraded, degradedSnap.Status);

        // 结束时顺便标记失败（先非 Important = Error，再 Important = Critical 升级穿透去重，最后成功恢复）
        await registry.HandleJobFinishAsync(new JobFinishRequest
        {
            RunId = runId,
            JobId = "job-a",
            ExecId = "e-1",
            FinishedAt = time.GetUtcNow(),
            DurationMs = 20000,
            Success = false,
            Important = false,
            ErrorMessage = "首次失败",
            NextExpectedStartAt = time.GetUtcNow().AddSeconds(30),
            GracePeriodSeconds = 5,
        });

        var afterFinish = alerts.DrainAll();
        Assert.Contains(afterFinish, a => a.Kind == MonitorAlertKind.JobStuckRecovered && a.IsRecovery);
        Assert.Contains(afterFinish, a => a.Kind == MonitorAlertKind.JobFailed && a.Severity == IncidentSeverity.Error);

        // 再次非 Important 失败 → 去重不发告警
        await registry.HandleJobFinishAsync(new JobFinishRequest
        {
            RunId = runId,
            JobId = "job-a",
            ExecId = "e-2",
            FinishedAt = time.GetUtcNow(),
            DurationMs = 100,
            Success = false,
            Important = false,
            ErrorMessage = "第二次失败",
            NextExpectedStartAt = time.GetUtcNow().AddSeconds(30),
            GracePeriodSeconds = 5,
        });
        Assert.Empty(alerts.DrainAll());

        // 升级为 Important 失败 → 穿透去重发 Critical
        await registry.HandleJobFinishAsync(new JobFinishRequest
        {
            RunId = runId,
            JobId = "job-a",
            ExecId = "e-3",
            FinishedAt = time.GetUtcNow(),
            DurationMs = 100,
            Success = false,
            Important = true,
            ErrorMessage = "重要失败",
            NextExpectedStartAt = time.GetUtcNow().AddSeconds(30),
            GracePeriodSeconds = 5,
        });
        var escalated = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.JobFailed, escalated.Kind);
        Assert.Equal(IncidentSeverity.Critical, escalated.Severity);

        // 成功 → 发恢复
        await registry.HandleJobFinishAsync(new JobFinishRequest
        {
            RunId = runId,
            JobId = "job-a",
            ExecId = "e-4",
            FinishedAt = time.GetUtcNow(),
            DurationMs = 50,
            Success = true,
            FormatInfo = "OK",
            NextExpectedStartAt = time.GetUtcNow().AddSeconds(30),
            GracePeriodSeconds = 5,
        });
        var recovered = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.JobFailedRecovered, recovered.Kind);

        // 2. Job 漏调度 → 开始执行时恢复
        time.Advance(TimeSpan.FromSeconds(40));
        await registry.HandleHeartbeatAsync(new HeartbeatRequest { RunId = runId, ConnectionState = "Connected", SentAt = time.GetUtcNow() });
        await evaluator.EvaluateOnceAsync();
        var missed = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.JobMissed, missed.Kind);
        Assert.Contains("**预期启动**: <t:", missed.Detail);
        Assert.Contains("| <t:", missed.Detail);
        Assert.Contains("\n**宽限**: `5s`", missed.Detail);

        await registry.HandleJobStartAsync(new JobStartRequest
        {
            RunId = runId,
            JobId = "job-a",
            ExecId = "e-5",
            StartedAt = time.GetUtcNow(),
        });
        var missedRecovered = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.JobMissedRecovered, missedRecovered.Kind);
    }

    [Fact]
    public async Task Incident_DedupeCooldownEscalationAndResolve()
    {
        using var dir = new TempDirectory();
        var (registry, _, time, _, alerts, runId) = await CreateHarnessAsync(dir);

        // 首次 Warning
        await registry.HandleIncidentAsync(new IncidentReportRequest
        {
            RunId = runId,
            Category = "AI",
            Severity = IncidentSeverity.Warning,
            Title = "限流",
            DedupeKey = "rate-limit",
            OccurredAt = time.GetUtcNow(),
        });
        Assert.Single(alerts.DrainAll());

        // 10m 内重复 Warning → 合并抑制
        time.Advance(TimeSpan.FromMinutes(3));
        await registry.HandleIncidentAsync(new IncidentReportRequest
        {
            RunId = runId,
            Category = "AI",
            Severity = IncidentSeverity.Warning,
            Title = "限流",
            DedupeKey = "rate-limit",
            OccurredAt = time.GetUtcNow(),
        });
        Assert.Empty(alerts.DrainAll());

        // 严重度升级为 Critical → 穿透冷却立即告警并附带 SuppressedCount
        time.Advance(TimeSpan.FromMinutes(1));
        await registry.HandleIncidentAsync(new IncidentReportRequest
        {
            RunId = runId,
            Category = "AI",
            Severity = IncidentSeverity.Critical,
            Title = "配额耗尽",
            DedupeKey = "rate-limit",
            OccurredAt = time.GetUtcNow(),
        });
        var escalated = Assert.Single(alerts.DrainAll());
        Assert.Equal(IncidentSeverity.Critical, escalated.Severity);
        Assert.Equal(1, escalated.SuppressedCount);

        // 超过冷却窗口 → 再次告警
        time.Advance(TimeSpan.FromMinutes(11));
        await registry.HandleIncidentAsync(new IncidentReportRequest
        {
            RunId = runId,
            Category = "AI",
            Severity = IncidentSeverity.Critical,
            Title = "配额仍耗尽",
            DedupeKey = "rate-limit",
            OccurredAt = time.GetUtcNow(),
        });
        Assert.Single(alerts.DrainAll());

        // Resolved → 清理活跃故障并发恢复
        time.Advance(TimeSpan.FromMinutes(2));
        await registry.HandleIncidentAsync(new IncidentReportRequest
        {
            RunId = runId,
            Category = "AI",
            Severity = IncidentSeverity.Info,
            Title = "已恢复",
            DedupeKey = "rate-limit",
            Resolved = true,
            OccurredAt = time.GetUtcNow(),
        });
        var resolved = Assert.Single(alerts.DrainAll());
        Assert.Equal(MonitorAlertKind.IncidentResolved, resolved.Kind);
        Assert.True(registry.TryGetSnapshot("Bot1", out var snap));
        Assert.Empty(snap.ActiveIncidents);
        Assert.Equal(BotHealthStatus.Online, snap.Status);
    }

    [Fact]
    public async Task MuteAndRemove_SuppressesAlertsAndRemovesBot()
    {
        using var dir = new TempDirectory();
        var (registry, evaluator, time, _, alerts, _) = await CreateHarnessAsync(dir);

        Assert.True(await registry.SetMuteAsync("Bot1", TimeSpan.FromMinutes(10)));

        time.Advance(TimeSpan.FromSeconds(50));
        await evaluator.EvaluateOnceAsync();

        // 静音期间不推告警，但状态照常变为 Offline
        Assert.Empty(alerts.DrainAll());
        Assert.True(registry.TryGetSnapshot("Bot1", out var snap));
        Assert.Equal(BotHealthStatus.Offline, snap.Status);

        // 取消静音后移除 Bot
        Assert.True(await registry.SetMuteAsync("Bot1", TimeSpan.Zero));
        Assert.True(await registry.RemoveBotAsync("Bot1"));
        Assert.False(registry.TryGetSnapshot("Bot1", out _));
        Assert.Empty(registry.GetAllSnapshots());
    }
}
