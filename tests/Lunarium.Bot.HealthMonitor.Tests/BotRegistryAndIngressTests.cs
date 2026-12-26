using System.Net;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.HealthMonitor.Ingress;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class BotRegistryAndIngressTests
{
    private static BotRegisterRequest CreateRegister(
        string botId = "Lunarium.Bot.Ticket",
        string binName = "Lunarium.Bot.Ticket",
        string version = "v1",
        string startupId = "startup-1",
        int pid = 1001,
        string? unit = "lunariumbot-ticket.service",
        List<JobRegistrationSpec>? initialJobs = null,
        DateTimeOffset? startedAt = null)
    {
        return new BotRegisterRequest
        {
            BotId = botId,
            BinName = binName,
            Version = version,
            StartupId = startupId,
            Pid = pid,
            StartedAt = startedAt ?? new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero),
            SystemdUnit = unit,
            InitialJobs = initialJobs,
        };
    }

    [Fact]
    public async Task Register_FourBranches_DiscoveryReconnectRestartAndDuplicateConflict()
    {
        using var dir = new TempDirectory();
        await using var store = TestRegistryFactory.CreateStore(dir);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero));
        var liveness = new FakeLivenessChecker();
        var alerts = new RecordingAlertSink();
        var dashboard = new RecordingDashboardNotifier();
        var options = new MonitorOptions { IncidentDedupeMinutes = 10 };

        var registry = new BotRegistryService(TestLoggers.Create(), store, options, liveness, alerts, dashboard, time);

        // 分支 1：首次发现
        var first = await registry.HandleRegisterAsync(CreateRegister(
            version: "abc1111",
            startupId: "s-1",
            pid: 1001,
            initialJobs: [new JobRegistrationSpec { JobId = "cleanup", DisplayName = "清理任务" }]));

        Assert.True(first.Success);
        Assert.False(first.DuplicateConflict);
        Assert.NotEmpty(first.AllocRunId);
        Assert.Equal(options.HeartbeatIntervalSeconds, first.HeartbeatIntervalSeconds);
        Assert.Equal(options.HeartbeatTimeoutSeconds, first.HeartbeatTimeoutSeconds);
        Assert.Empty(alerts.DrainAll());

        // 分支 2：同 StartupId 续接（不计重启、不发告警）
        time.Advance(TimeSpan.FromSeconds(20));
        var reconnect = await registry.HandleRegisterAsync(CreateRegister(
            version: "abc1111",
            startupId: "s-1",
            pid: 1001));

        Assert.True(reconnect.Success);
        Assert.NotEqual(first.AllocRunId, reconnect.AllocRunId);
        Assert.True(registry.TryGetSnapshot("Lunarium.Bot.Ticket", out var afterReconnect));
        Assert.Equal(0, afterReconnect.RestartCount);
        Assert.Equal(BotHealthStatus.Online, afterReconnect.Status);
        Assert.Empty(alerts.DrainAll());

        // 旧 RunId 应失效并要求重注册
        var staleHb = await registry.HandleHeartbeatAsync(new HeartbeatRequest
        {
            RunId = first.AllocRunId,
            ConnectionState = "Connected",
            SentAt = time.GetUtcNow(),
        });
        Assert.False(staleHb.Accepted);
        Assert.True(staleHb.NeedReRegister);

        // 分支 4：异 StartupId 且旧 PID 仍存活 → 双开冲突（保留原 RunId 并冷却去重）
        liveness.AliveProcesses.Add((1001, "Lunarium.Bot.Ticket"));
        time.Advance(TimeSpan.FromSeconds(10));
        var dup1 = await registry.HandleRegisterAsync(CreateRegister(
            version: "abc2222",
            startupId: "s-2",
            pid: 2002));

        Assert.False(dup1.Success);
        Assert.True(dup1.DuplicateConflict);
        Assert.NotNull(dup1.Warning);

        var dupAlerts1 = alerts.DrainAll();
        var conflictAlert = Assert.Single(dupAlerts1);
        Assert.Equal(MonitorAlertKind.DuplicateBotConflict, conflictAlert.Kind);
        Assert.Equal(IncidentSeverity.Critical, conflictAlert.Severity);

        // 原 RunId 仍然有效
        var validHb = await registry.HandleHeartbeatAsync(new HeartbeatRequest
        {
            RunId = reconnect.AllocRunId,
            ConnectionState = "Connected",
            LatencyMs = 30,
            SentAt = time.GetUtcNow(),
        });
        Assert.True(validHb.Accepted);

        // 60s 内重试冲突请求不应重复刷屏告警
        time.Advance(TimeSpan.FromSeconds(60));
        var dup2 = await registry.HandleRegisterAsync(CreateRegister(
            version: "abc2222",
            startupId: "s-2",
            pid: 2002));
        Assert.True(dup2.DuplicateConflict);
        Assert.Empty(alerts.DrainAll());

        // 保持 DuplicateConflict 状态不被原进程心跳覆盖
        Assert.True(registry.TryGetSnapshot("Lunarium.Bot.Ticket", out var conflictSnap));
        Assert.Equal(BotHealthStatus.DuplicateConflict, conflictSnap.Status);

        // 分支 3：旧 PID 已退出后，新进程正常重启
        liveness.AliveProcesses.Remove((1001, "Lunarium.Bot.Ticket"));
        time.Advance(TimeSpan.FromSeconds(30));
        var restart = await registry.HandleRegisterAsync(CreateRegister(
            version: "abc2222",
            startupId: "s-2",
            pid: 2002));

        Assert.True(restart.Success);
        Assert.False(restart.DuplicateConflict);
        Assert.True(registry.TryGetSnapshot("Lunarium.Bot.Ticket", out var restartedSnap));
        Assert.Equal(BotHealthStatus.Online, restartedSnap.Status);
        Assert.Equal(1, restartedSnap.RestartCount);
        Assert.Equal("abc2222", restartedSnap.Version);
        Assert.Equal(2002, restartedSnap.Pid);
        Assert.Null(restartedSnap.DuplicateConflictWarning);
    }

    [Fact]
    public async Task PersistenceAndMonitorRestart_TriggersNeedReRegister_PreservesBindings_AndAlertsUnreturnedBots()
    {
        using var dir = new TempDirectory();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero));
        var liveness = new FakeLivenessChecker();
        var alerts = new RecordingAlertSink();
        var dashboard = new RecordingDashboardNotifier();
        var options = new MonitorOptions { HeartbeatTimeoutSeconds = 45 };

        string oldRunId;
        await using (var store1 = TestRegistryFactory.CreateStore(dir, "RestartRegistry"))
        {
            var registry1 = new BotRegistryService(TestLoggers.Create(), store1, options, liveness, alerts, dashboard, time);
            var regA = await registry1.HandleRegisterAsync(CreateRegister(botId: "BotA", binName: "BotA", startupId: "sa", pid: 101));
            await registry1.HandleRegisterAsync(CreateRegister(botId: "BotB", binName: "BotB", startupId: "sb", pid: 102));
            await registry1.SetBotListMessageIdsAsync(999UL, 888UL, [777UL, 778UL]);
            await registry1.SetPanelMessagesAsync(999UL, 888UL, [new PanelMessageBinding { PanelKey = "BotA::pg", MessageId = 555UL }]);
            await registry1.SetSystemMessageIdAsync(999UL, 888UL, 666UL);
            await registry1.SetBotListMessageIdsAsync(999UL, 888UL, [777UL, 778UL, 779UL]);
            oldRunId = regA.AllocRunId;
            await registry1.FlushAsync();
        }

        // 模拟 Monitor 重启：重建 DocumentStore 与 BotRegistryService
        time.Advance(TimeSpan.FromSeconds(5));
        await using var store2 = TestRegistryFactory.CreateStore(dir, "RestartRegistry");
        var registry2 = new BotRegistryService(TestLoggers.Create(), store2, options, liveness, alerts, dashboard, time);
        var evaluator = new HealthEvaluator(
            TestLoggers.Create(),
            registry2,
            new NullOfflineDiagnosticProbe(),
            dashboard,
            options,
            time);

        // 旧 RunId 收到 NeedReRegister
        var hbAck = await registry2.HandleHeartbeatAsync(new HeartbeatRequest
        {
            RunId = oldRunId,
            ConnectionState = "Connected",
            SentAt = time.GetUtcNow(),
        });
        Assert.False(hbAck.Accepted);
        Assert.True(hbAck.NeedReRegister);

        // BotA 用相同 StartupId 重注册：不计重启、不发告警，且展示板系统消息与分页 Bot 汇总 ID 互不覆盖完整恢复
        var reRegA = await registry2.HandleRegisterAsync(CreateRegister(botId: "BotA", binName: "BotA", startupId: "sa", pid: 101));
        Assert.True(reRegA.Success);
        Assert.True(registry2.TryGetSnapshot("BotA", out var snapA));
        Assert.Equal(0, snapA.RestartCount);
        var sysBinding = Assert.Single(registry2.GetGuildDashboardBindings());
        Assert.Equal(666UL, sysBinding.SystemMessageId);
        Assert.Equal([777UL, 778UL, 779UL], sysBinding.BotListMessageIds);
        var panelBinding = Assert.Single(sysBinding.PanelMessages);
        Assert.Equal("BotA::pg", panelBinding.PanelKey);
        Assert.Equal(555UL, panelBinding.MessageId);

        // 宽限期内 BotB 尚未告警（保持 BotA 正常上报心跳）
        time.Advance(TimeSpan.FromSeconds(30));
        await registry2.HandleHeartbeatAsync(new HeartbeatRequest
        {
            RunId = reRegA.AllocRunId,
            ConnectionState = "Connected",
            SentAt = time.GetUtcNow(),
        });
        await evaluator.EvaluateOnceAsync();
        Assert.Empty(alerts.DrainAll());

        // 宽限期满后 BotB 应被抓出 Offline 并告警（BotA 仍存活）
        time.Advance(TimeSpan.FromSeconds(20));
        await registry2.HandleHeartbeatAsync(new HeartbeatRequest
        {
            RunId = reRegA.AllocRunId,
            ConnectionState = "Connected",
            SentAt = time.GetUtcNow(),
        });
        await evaluator.EvaluateOnceAsync();
        var offlineAlerts = alerts.DrainAll();
        var botBAlert = Assert.Single(offlineAlerts);
        Assert.Equal("BotB", botBAlert.BotId);
        Assert.Equal(MonitorAlertKind.BotOffline, botBAlert.Kind);
    }

    [Fact]
    public async Task SameProcessReconnect_DoesNotRegressNextExpectedStartAt_AndAdvancesWhenNewer()
    {
        using var dir = new TempDirectory();
        var t0 = new DateTimeOffset(2026, 12, 25, 1, 53, 39, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2026, 12, 25, 9, 18, 29, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 25, 9, 28, 29, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 12, 25, 9, 20, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(t1.AddMinutes(-10));
        var liveness = new FakeLivenessChecker();
        var alerts = new RecordingAlertSink();
        var dashboard = new RecordingDashboardNotifier();
        var options = new MonitorOptions { HeartbeatTimeoutSeconds = 45 };

        await using (var store1 = TestRegistryFactory.CreateStore(dir, "ReconnectJobsRegistry"))
        {
            var registry1 = new BotRegistryService(TestLoggers.Create(), store1, options, liveness, alerts, dashboard, time);
            var reg = await registry1.HandleRegisterAsync(CreateRegister(
                botId: "Archive",
                binName: "Lunarium.Bot.Archive",
                startupId: "s-1",
                pid: 4056191,
                initialJobs:
                [
                    new JobRegistrationSpec
                    {
                        JobId = "archive-cycle",
                        DisplayName = "定时归档巡检",
                        NextExpectedStartAt = t0,
                        GracePeriodSeconds = 180,
                    },
                ]));

            await registry1.HandleJobFinishAsync(new JobFinishRequest
            {
                RunId = reg.AllocRunId,
                JobId = "archive-cycle",
                ExecId = "exec-1",
                FinishedAt = time.GetUtcNow(),
                DurationMs = 1000,
                Success = true,
                NextExpectedStartAt = t1,
                GracePeriodSeconds = 180,
            });
            await registry1.FlushAsync();
        }

        // 模拟 Monitor 重启后旧进程同 StartupId 续接，且携带过期的开机时间 t0
        await using var store2 = TestRegistryFactory.CreateStore(dir, "ReconnectJobsRegistry");
        var registry2 = new BotRegistryService(TestLoggers.Create(), store2, options, liveness, alerts, dashboard, time);
        var evaluator = new HealthEvaluator(
            TestLoggers.Create(),
            registry2,
            new NullOfflineDiagnosticProbe(),
            dashboard,
            options,
            time);

        await registry2.HandleRegisterAsync(CreateRegister(
            botId: "Archive",
            binName: "Lunarium.Bot.Archive",
            startupId: "s-1",
            pid: 4056191,
            initialJobs:
            [
                new JobRegistrationSpec
                {
                    JobId = "archive-cycle",
                    DisplayName = "定时归档巡检",
                    NextExpectedStartAt = t0,
                    GracePeriodSeconds = 180,
                },
            ]));

        Assert.True(registry2.TryGetSnapshot("Archive", out var afterStaleReconnect));
        Assert.Equal(t1, Assert.Single(afterStaleReconnect.Jobs).NextExpectedStartAt);
        await evaluator.EvaluateOnceAsync();
        Assert.Empty(alerts.DrainAll());

        // 同 StartupId 续接携带更新的 t2 时应正常前推
        await registry2.HandleRegisterAsync(CreateRegister(
            botId: "Archive",
            binName: "Lunarium.Bot.Archive",
            startupId: "s-1",
            pid: 4056191,
            initialJobs:
            [
                new JobRegistrationSpec
                {
                    JobId = "archive-cycle",
                    DisplayName = "定时归档巡检",
                    NextExpectedStartAt = t2,
                    GracePeriodSeconds = 180,
                },
            ]));

        Assert.True(registry2.TryGetSnapshot("Archive", out var afterNewerReconnect));
        Assert.Equal(t2, Assert.Single(afterNewerReconnect.Jobs).NextExpectedStartAt);

        // 异 StartupId 且旧 PID 已退出（正常重启），应清空并接受新进程的 t3
        await registry2.HandleRegisterAsync(CreateRegister(
            botId: "Archive",
            binName: "Lunarium.Bot.Archive",
            startupId: "s-2",
            pid: 4056999,
            initialJobs:
            [
                new JobRegistrationSpec
                {
                    JobId = "archive-cycle",
                    DisplayName = "定时归档巡检",
                    NextExpectedStartAt = t3,
                    GracePeriodSeconds = 180,
                },
            ]));

        Assert.True(registry2.TryGetSnapshot("Archive", out var afterRestart));
        Assert.Equal(t3, Assert.Single(afterRestart.Jobs).NextExpectedStartAt);
    }

    [Fact]
    public async Task HealthIngressServer_EndToEnd_HandlesAuthValidationAndAllSixRoutes()
    {
        using var dir = new TempDirectory();
        await using var store = TestRegistryFactory.CreateStore(dir, "IngressRegistry");
        var port = TestPorts.GetFreeLoopbackPort();
        var tokenPath = Path.Combine(dir.Path, "rpc.token");
        File.WriteAllText(tokenPath, "ingress-secret");

        var registry = new BotRegistryService(
            TestLoggers.Create(),
            store,
            new MonitorOptions(),
            new FakeLivenessChecker(),
            new RecordingAlertSink(),
            new RecordingDashboardNotifier());

        await using var server = new HealthIngressServer(
            TestLoggers.Create(),
            new LocalRpcServerConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = port,
                AuthTokenFile = tokenPath,
            },
            registry);
        server.Start();

        using var unauthorizedClient = new LocalHttpClient(TestLoggers.Create(), new LocalHttpClientOptions
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            AuthToken = "wrong-token",
        });
        var unauth = await unauthorizedClient.PostAsync(
            HealthProtoRoutes.Register,
            CreateRegister(),
            HealthProtoJson.Context.BotRegisterRequest,
            HealthProtoJson.Context.BotRegisterResponse);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using var client = new LocalHttpClient(TestLoggers.Create(), new LocalHttpClientOptions
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            AuthToken = "ingress-secret",
        });

        // 400 参数校验
        var badReq = await client.PostAsync(
            HealthProtoRoutes.Register,
            CreateRegister(botId: "", pid: 0),
            HealthProtoJson.Context.BotRegisterRequest,
            HealthProtoJson.Context.BotRegisterResponse);
        Assert.Equal(HttpStatusCode.BadRequest, badReq.StatusCode);

        // 1. Register
        var regRes = await client.PostAsync(
            HealthProtoRoutes.Register,
            CreateRegister(),
            HealthProtoJson.Context.BotRegisterRequest,
            HealthProtoJson.Context.BotRegisterResponse);
        Assert.True(regRes.IsSuccess);
        Assert.True(regRes.Body!.Success);
        var runId = regRes.Body.AllocRunId;

        // 2. Heartbeat
        var hbRes = await client.PostAsync(
            HealthProtoRoutes.Heartbeat,
            new HeartbeatRequest
            {
                RunId = runId,
                ConnectionState = "Connected",
                LatencyMs = 25,
                WorkingSetBytes = 64 * 1024 * 1024,
                GcHeapBytes = 16 * 1024 * 1024,
                ThreadCount = 12,
                SentAt = DateTimeOffset.UtcNow,
            },
            HealthProtoJson.Context.HeartbeatRequest,
            HealthProtoJson.Context.HealthAckResponse);
        Assert.True(hbRes.IsSuccess && hbRes.Body!.Accepted);

        // 3. JobStart
        var startRes = await client.PostAsync(
            HealthProtoRoutes.JobStart,
            new JobStartRequest
            {
                RunId = runId,
                JobId = "sync",
                ExecId = "exec-1",
                DisplayName = "同步任务",
                StartedAt = DateTimeOffset.UtcNow,
            },
            HealthProtoJson.Context.JobStartRequest,
            HealthProtoJson.Context.HealthAckResponse);
        Assert.True(startRes.IsSuccess && startRes.Body!.Accepted);

        // 4. JobFinish
        var finishRes = await client.PostAsync(
            HealthProtoRoutes.JobFinish,
            new JobFinishRequest
            {
                RunId = runId,
                JobId = "sync",
                ExecId = "exec-1",
                FinishedAt = DateTimeOffset.UtcNow,
                DurationMs = 120,
                Success = true,
                FormatInfo = "完成",
            },
            HealthProtoJson.Context.JobFinishRequest,
            HealthProtoJson.Context.HealthAckResponse);
        Assert.True(finishRes.IsSuccess && finishRes.Body!.Accepted);

        // 5. Incident
        var incidentRes = await client.PostAsync(
            HealthProtoRoutes.Incident,
            new IncidentReportRequest
            {
                RunId = runId,
                Category = "DB",
                Severity = IncidentSeverity.Warning,
                Title = "慢查询",
                DedupeKey = "slow-q",
                OccurredAt = DateTimeOffset.UtcNow,
            },
            HealthProtoJson.Context.IncidentReportRequest,
            HealthProtoJson.Context.HealthAckResponse);
        Assert.True(incidentRes.IsSuccess && incidentRes.Body!.Accepted);

        // 6. Shutdown
        var shutdownRes = await client.PostAsync(
            HealthProtoRoutes.Shutdown,
            new BotShutdownRequest
            {
                RunId = runId,
                Reason = "维护重启",
                SentAt = DateTimeOffset.UtcNow,
            },
            HealthProtoJson.Context.BotShutdownRequest,
            HealthProtoJson.Context.HealthAckResponse);
        Assert.True(shutdownRes.IsSuccess && shutdownRes.Body!.Accepted);

        Assert.True(registry.TryGetSnapshot("Lunarium.Bot.Ticket", out var snap));
        Assert.Equal(BotHealthStatus.Restarting, snap.Status);
        Assert.Single(snap.JobHistory);
        Assert.Single(snap.ActiveIncidents);
    }

    [Fact]
    public async Task JobStartAndUnchangedFinish_DoNotMarkBotDirty_ButChangesAndFailuresDo()
    {
        using var dir = new TempDirectory();
        await using var store = TestRegistryFactory.CreateStore(dir);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 4, 0, 0, TimeSpan.Zero));
        var dashboard = new RecordingDashboardNotifier();
        var registry = new BotRegistryService(
            TestLoggers.Create(),
            store,
            new MonitorOptions(),
            new FakeLivenessChecker(),
            new RecordingAlertSink(),
            dashboard,
            time);

        var reg = await registry.HandleRegisterAsync(CreateRegister(
            botId: "Lunarium.Bot.PgSqlMonitor",
            binName: "Lunarium.Bot.PgSqlMonitor"));
        while (dashboard.DirtyBots.TryDequeue(out _)) { }

        // 常规 JobStart 不标脏
        await registry.HandleJobStartAsync(new JobStartRequest
        {
            RunId = reg.AllocRunId,
            JobId = "pg-activity-check",
            ExecId = "e-1",
            StartedAt = time.GetUtcNow(),
        });
        Assert.Empty(dashboard.DirtyBots);

        // 首次 JobFinish 标脏
        await registry.HandleJobFinishAsync(new JobFinishRequest
        {
            RunId = reg.AllocRunId,
            JobId = "pg-activity-check",
            ExecId = "e-1",
            FinishedAt = time.GetUtcNow(),
            DurationMs = 20,
            Success = true,
            FormatInfo = "慢查询 0 · 长事务 0",
        });
        Assert.Single(dashboard.DirtyBots);
        while (dashboard.DirtyBots.TryDequeue(out _)) { }

        // 相同摘要重复成功 JobFinish 不标脏
        await registry.HandleJobFinishAsync(new JobFinishRequest
        {
            RunId = reg.AllocRunId,
            JobId = "pg-activity-check",
            ExecId = "e-2",
            FinishedAt = time.GetUtcNow().AddSeconds(30),
            DurationMs = 18,
            Success = true,
            FormatInfo = "慢查询 0 · 长事务 0",
        });
        Assert.Empty(dashboard.DirtyBots);

        // 摘要变更立即标脏
        await registry.HandleJobFinishAsync(new JobFinishRequest
        {
            RunId = reg.AllocRunId,
            JobId = "pg-activity-check",
            ExecId = "e-3",
            FinishedAt = time.GetUtcNow().AddSeconds(60),
            DurationMs = 25,
            Success = true,
            FormatInfo = "慢查询 1 · 长事务 0",
        });
        Assert.Single(dashboard.DirtyBots);
        while (dashboard.DirtyBots.TryDequeue(out _)) { }

        // 失败立即标脏
        await registry.HandleJobFinishAsync(new JobFinishRequest
        {
            RunId = reg.AllocRunId,
            JobId = "pg-activity-check",
            ExecId = "e-4",
            FinishedAt = time.GetUtcNow().AddSeconds(90),
            DurationMs = 10,
            Success = false,
            ErrorMessage = "timeout",
        });
        Assert.Single(dashboard.DirtyBots);
    }
}
