using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;

using Discord;
using Discord.WebSocket;

using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Framework.Tests.TestSupport;
using Lunarium.Bot.Proto.Health;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;
using Lunarium.Scheduler.Models;

using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Framework.Tests.Health;

public sealed class HealthReporterAndMonitorTests
{
    private const string AuthToken = "health-test-token";

    private sealed class TriggeredAsyncJob(Func<Task> onExecute) : IAsyncJob
    {
        public Task ExecuteAsync() => onExecute();
    }

    private sealed class SingleServiceProvider(object instance) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == instance.GetType() ? instance : null;
    }

    private sealed class FakeHealthServer : IAsyncDisposable
    {
        private readonly LocalHttpServer _server;

        public int Port { get; }
        public ConcurrentQueue<BotRegisterRequest> Registers { get; } = new();
        public ConcurrentQueue<HeartbeatRequest> Heartbeats { get; } = new();
        public ConcurrentQueue<JobStartRequest> JobStarts { get; } = new();
        public ConcurrentQueue<JobFinishRequest> JobFinishes { get; } = new();
        public ConcurrentQueue<IncidentReportRequest> Incidents { get; } = new();
        public ConcurrentQueue<PanelReportRequest> Panels { get; } = new();
        public ConcurrentQueue<BotShutdownRequest> Shutdowns { get; } = new();

        public Func<BotRegisterRequest, BotRegisterResponse> OnRegister { get; set; }
        public Func<HeartbeatRequest, HealthAckResponse> OnHeartbeat { get; set; }
        public Func<IncidentReportRequest, HealthAckResponse> OnIncident { get; set; }
        public Func<PanelReportRequest, HealthAckResponse> OnPanel { get; set; }

        public FakeHealthServer(string? authToken = AuthToken)
        {
            Port = TestPorts.GetFreeLoopbackPort();
            var runSeq = 0;

            OnRegister = _ => new BotRegisterResponse
            {
                Success = true,
                AllocRunId = $"run-{Interlocked.Increment(ref runSeq)}",
                HeartbeatIntervalSeconds = 1,
                HeartbeatTimeoutSeconds = 10,
            };
            OnHeartbeat = _ => new HealthAckResponse { Accepted = true };
            OnIncident = _ => new HealthAckResponse { Accepted = true };
            OnPanel = _ => new HealthAckResponse { Accepted = true };

            _server = new LocalHttpServer(TestLoggers.Create("FakeHealthServer"), new LocalHttpServerOptions
            {
                Port = Port,
                AuthToken = authToken,
            });

            _server.MapPost(
                HealthProtoRoutes.Register,
                HealthProtoJson.Context.BotRegisterRequest,
                HealthProtoJson.Context.BotRegisterResponse,
                (req, _) =>
                {
                    Registers.Enqueue(req);
                    return Task.FromResult(RpcResult<BotRegisterResponse>.Ok(OnRegister(req)));
                });

            _server.MapPost(
                HealthProtoRoutes.Heartbeat,
                HealthProtoJson.Context.HeartbeatRequest,
                HealthProtoJson.Context.HealthAckResponse,
                (req, _) =>
                {
                    Heartbeats.Enqueue(req);
                    return Task.FromResult(RpcResult<HealthAckResponse>.Ok(OnHeartbeat(req)));
                });

            _server.MapPost(
                HealthProtoRoutes.JobStart,
                HealthProtoJson.Context.JobStartRequest,
                HealthProtoJson.Context.HealthAckResponse,
                (req, _) =>
                {
                    JobStarts.Enqueue(req);
                    return Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true }));
                });

            _server.MapPost(
                HealthProtoRoutes.JobFinish,
                HealthProtoJson.Context.JobFinishRequest,
                HealthProtoJson.Context.HealthAckResponse,
                (req, _) =>
                {
                    JobFinishes.Enqueue(req);
                    return Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true }));
                });

            _server.MapPost(
                HealthProtoRoutes.Incident,
                HealthProtoJson.Context.IncidentReportRequest,
                HealthProtoJson.Context.HealthAckResponse,
                (req, _) =>
                {
                    Incidents.Enqueue(req);
                    return Task.FromResult(RpcResult<HealthAckResponse>.Ok(OnIncident(req)));
                });

            _server.MapPost(
                HealthProtoRoutes.Panel,
                HealthProtoJson.Context.PanelReportRequest,
                HealthProtoJson.Context.HealthAckResponse,
                (req, _) =>
                {
                    Panels.Enqueue(req);
                    return Task.FromResult(RpcResult<HealthAckResponse>.Ok(OnPanel(req)));
                });

            _server.MapPost(
                HealthProtoRoutes.Shutdown,
                HealthProtoJson.Context.BotShutdownRequest,
                HealthProtoJson.Context.HealthAckResponse,
                (req, _) =>
                {
                    Shutdowns.Enqueue(req);
                    return Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true }));
                });

            _server.Start();
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }

    private static string CreateTokenFile(string dir, string token = AuthToken)
    {
        var path = Path.Combine(dir, "health.token");
        File.WriteAllText(path, token);
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(predicate(), $"条件在 {timeout.TotalSeconds:F1}s 内未满足。");
    }

    [Fact]
    public async Task Register_SendsInitialJobsAndToken_AppliesHeartbeatInterval_AndSendsShutdown()
    {
        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();

        var config = new HealthConfig
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = server.Port,
            AuthTokenFile = CreateTokenFile(dir.Path),
            BotId = "custom-bot-id",
            SystemdUnit = "lunariumbot-custom.service",
        };

        await using var reporter = new HealthReporter(
            config,
            TestLoggers.Create("Reporter"),
            () => ("Connected", 37),
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
                BinNameOverride = "Lunarium.Bot.Test",
                VersionOverride = "deadbeef",
                StartupIdOverride = "startup-fixed",
                PidOverride = 12345,
            });

        var expectedNext = DateTimeOffset.UtcNow.AddMinutes(5);
        reporter.RegisterInitialJobs(
        [
            new JobRegistrationSpec
            {
                JobId = "cleanup",
                DisplayName = "定期清理",
                NextExpectedStartAt = expectedNext,
                GracePeriodSeconds = 60,
            },
        ]);

        reporter.Start();

        await WaitUntilAsync(() => server.Heartbeats.Count >= 2, TimeSpan.FromSeconds(5));
        await reporter.StopAsync("测试停机");

        Assert.True(server.Registers.TryDequeue(out var reg));
        Assert.Equal("custom-bot-id", reg.BotId);
        Assert.Equal("Lunarium.Bot.Test", reg.BinName);
        Assert.Equal("deadbeef", reg.Version);
        Assert.Equal("startup-fixed", reg.StartupId);
        Assert.Equal(12345, reg.Pid);
        Assert.Equal("lunariumbot-custom.service", reg.SystemdUnit);
        Assert.NotNull(reg.InitialJobs);
        Assert.Single(reg.InitialJobs);
        Assert.Equal("cleanup", reg.InitialJobs[0].JobId);
        Assert.Equal(expectedNext, reg.InitialJobs[0].NextExpectedStartAt);

        Assert.True(server.Heartbeats.TryDequeue(out var hb));
        Assert.Equal("run-1", hb.RunId);
        Assert.Equal("Connected", hb.ConnectionState);
        Assert.Equal(37, hb.LatencyMs);
        Assert.True(hb.WorkingSetBytes > 0);
        Assert.True(hb.GcHeapBytes > 0);
        Assert.True(hb.ThreadCount > 0);

        Assert.True(server.Shutdowns.TryDequeue(out var shutdown));
        Assert.Equal("run-1", shutdown.RunId);
        Assert.Equal("测试停机", shutdown.Reason);
    }

    [Fact]
    public async Task NeedReRegister_OnHeartbeatAndIncident_KeepsStartupIdAndResendsIncidentOnce()
    {
        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();

        var heartbeatCalls = 0;
        server.OnHeartbeat = _ =>
        {
            var call = Interlocked.Increment(ref heartbeatCalls);
            return call == 1
                ? new HealthAckResponse { Accepted = false, NeedReRegister = true }
                : new HealthAckResponse { Accepted = true };
        };

        var incidentCalls = 0;
        server.OnIncident = _ =>
        {
            var call = Interlocked.Increment(ref incidentCalls);
            return call == 1
                ? new HealthAckResponse { Accepted = false, NeedReRegister = true }
                : new HealthAckResponse { Accepted = true };
        };

        var config = new HealthConfig
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = server.Port,
            AuthTokenFile = CreateTokenFile(dir.Path),
        };

        await using var reporter = new HealthReporter(
            config,
            TestLoggers.Create("ReporterReReg"),
            () => ("Connected", 20),
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
                StartupIdOverride = "startup-stable",
            });

        reporter.Start();
        await WaitUntilAsync(() => server.Registers.Count >= 2 && server.Heartbeats.Count >= 2, TimeSpan.FromSeconds(5));

        reporter.EnqueueIncident("AI", IncidentSeverity.Error, "模型异常", "HTTP 500", "ai-err");
        await WaitUntilAsync(() => server.Incidents.Count >= 2 && server.Registers.Count >= 3, TimeSpan.FromSeconds(5));

        var registers = server.Registers.ToArray();
        Assert.All(registers, r => Assert.Equal("startup-stable", r.StartupId));

        var incidents = server.Incidents.ToArray();
        Assert.Equal("run-2", incidents[0].RunId);
        Assert.Equal("run-3", incidents[1].RunId);
        Assert.Equal("模型异常", incidents[1].Title);
    }

    [Fact]
    public async Task NeedReRegister_UpdatesInitialJobsOnJobStartAndFinish()
    {
        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();

        var forceReRegister = false;
        server.OnHeartbeat = _ =>
        {
            if (forceReRegister)
            {
                forceReRegister = false;
                return new HealthAckResponse { Accepted = false, NeedReRegister = true };
            }

            return new HealthAckResponse { Accepted = true };
        };

        var config = new HealthConfig
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = server.Port,
            AuthTokenFile = CreateTokenFile(dir.Path),
        };

        await using var reporter = new HealthReporter(
            config,
            TestLoggers.Create("ReporterInitialJobs"),
            () => ("Connected", 15),
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
                StartupIdOverride = "startup-jobs",
            });

        var t0 = new DateTimeOffset(2026, 12, 25, 1, 53, 39, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2026, 12, 25, 9, 18, 29, TimeSpan.Zero);

        reporter.RegisterInitialJobs(
        [
            new JobRegistrationSpec
            {
                JobId = "archive-cycle",
                DisplayName = "定时归档巡检",
                NextExpectedStartAt = t0,
                GracePeriodSeconds = 180,
            },
        ]);

        reporter.Start();
        await WaitUntilAsync(() => server.Registers.Count >= 1, TimeSpan.FromSeconds(5));
        var reg1 = Assert.Single(server.Registers);
        Assert.Equal(t0, Assert.Single(reg1.InitialJobs!).NextExpectedStartAt);

        // 任务开始后触发 NeedReRegister，缓存的 NextExpectedStartAt 应已置空
        reporter.EnqueueJobStart("archive-cycle", "exec-1", t0, displayName: "定时归档巡检", gracePeriodSeconds: 180);
        await WaitUntilAsync(() => server.JobStarts.Count >= 1, TimeSpan.FromSeconds(5));
        forceReRegister = true;
        await WaitUntilAsync(() => server.Registers.Count >= 2, TimeSpan.FromSeconds(5));
        var reg2 = server.Registers.ToArray()[1];
        var jobAfterStart = Assert.Single(reg2.InitialJobs!);
        Assert.Null(jobAfterStart.NextExpectedStartAt);
        Assert.Equal("定时归档巡检", jobAfterStart.DisplayName);

        // 任务完成后触发 NeedReRegister，缓存的 NextExpectedStartAt 应已刷新为 t1
        reporter.EnqueueJobFinish(
            "archive-cycle",
            "exec-1",
            t1.AddMinutes(-10),
            durationMs: 1200,
            success: true,
            important: false,
            nextExpectedStartAt: t1,
            gracePeriodSeconds: 180);
        await WaitUntilAsync(() => server.JobFinishes.Count >= 1, TimeSpan.FromSeconds(5));
        forceReRegister = true;
        await WaitUntilAsync(() => server.Registers.Count >= 3, TimeSpan.FromSeconds(5));
        var reg3 = server.Registers.ToArray()[2];
        var jobAfterFinish = Assert.Single(reg3.InitialJobs!);
        Assert.Equal(t1, jobAfterFinish.NextExpectedStartAt);
        Assert.Equal(180, jobAfterFinish.GracePeriodSeconds);
    }

    [Fact]
    public async Task UnreachableMonitor_DegradesWithoutThrowing()
    {
        var closedPort = TestPorts.GetFreeLoopbackPort();
        using var discordClient = new DiscordSocketClient();
        await using var monitor = new HealthMonitor(
            discordClient,
            TestLoggers.Create("UnreachableMonitor"),
            new HealthConfig { Enabled = true, Host = "127.0.0.1", Port = closedPort },
            new HealthReporterOptions
            {
                HttpTimeout = TimeSpan.FromMilliseconds(300),
                ShutdownTimeout = TimeSpan.FromMilliseconds(200),
                DrainOnStopTimeout = TimeSpan.FromMilliseconds(200),
                RegisterRetryInterval = TimeSpan.FromSeconds(5),
            });

        monitor.StartReporting();
        var value = await monitor.RunJobAsync("offline-job", ctx =>
        {
            ctx.SetSummary("本地照常运行");
            return Task.FromResult(42);
        });
        monitor.ReportIncident("DB", IncidentSeverity.Warning, "连接抖动");

        Assert.Equal(42, value);
        await monitor.StopReportingAsync("stop");
    }

    [Fact]
    public async Task HealthMonitor_RunJobAsync_HandlesDisabledAndEnabledPaths_AndRethrowsExceptions()
    {
        using var disabledClient = new DiscordSocketClient();
        await using (var disabledMonitor = new HealthMonitor(
            disabledClient,
            TestLoggers.Create("DisabledMonitor"),
            new HealthConfig { Enabled = false }))
        {
            var result = await disabledMonitor.RunJobAsync("noop-job", _ => Task.FromResult("ok"));
            Assert.Equal("ok", result);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                disabledMonitor.RunJobAsync("noop-fail", _ => throw new InvalidOperationException("boom")));
        }

        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();
        using var enabledClient = new DiscordSocketClient();
        await using var monitor = new HealthMonitor(
            enabledClient,
            TestLoggers.Create("EnabledMonitor"),
            new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = server.Port,
                AuthTokenFile = CreateTokenFile(dir.Path),
            },
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
            });

        monitor.StartReporting();
        await WaitUntilAsync(() => server.Registers.Count >= 1, TimeSpan.FromSeconds(5));

        var nextRun = DateTimeOffset.UtcNow.AddMinutes(10);
        var computed = await monitor.RunJobAsync(
            "archive-job",
            ctx =>
            {
                ctx.SetSummary("归档 3 个帖子");
                ctx.SetNextExpectedStart(nextRun);
                return Task.FromResult(3);
            },
            new HealthJobOptions
            {
                DisplayName = "归档周期",
                Timeout = TimeSpan.FromMinutes(1),
                StartMessage = "开始扫描",
            });
        Assert.Equal(3, computed);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            monitor.RunJobAsync(
                "critical-job",
                _ => throw new InvalidOperationException("数据库断开"),
                new HealthJobOptions { ImportantOnFailure = true }));

        await WaitUntilAsync(() => server.JobStarts.Count >= 2 && server.JobFinishes.Count >= 2, TimeSpan.FromSeconds(5));

        var starts = server.JobStarts.ToArray();
        var finishes = server.JobFinishes.ToArray();

        Assert.Equal("archive-job", starts[0].JobId);
        Assert.Equal("归档周期", starts[0].DisplayName);
        Assert.NotNull(starts[0].DeadlineAt);
        Assert.Equal("开始扫描", starts[0].StartMessage);

        Assert.True(finishes[0].Success);
        Assert.False(finishes[0].Important);
        Assert.Equal("归档 3 个帖子", finishes[0].FormatInfo);
        Assert.Equal(nextRun, finishes[0].NextExpectedStartAt);

        Assert.False(finishes[1].Success);
        Assert.True(finishes[1].Important);
        Assert.Contains("InvalidOperationException: 数据库断开", finishes[1].ErrorMessage);
    }

    [Fact]
    public async Task HealthMonitor_RegisterScheduledJobs_AndRunScheduledJobAsync_IntegratesWithScheduler()
    {
        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();
        using var discordClient = new DiscordSocketClient();
        var logger = TestLoggers.Create("SchedulerIntegration");

        await using var monitor = new HealthMonitor(
            discordClient,
            logger,
            new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = server.Port,
                AuthTokenFile = CreateTokenFile(dir.Path),
            },
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
            });

        var jobInstance = new TriggeredAsyncJob(() => Task.CompletedTask);
        await using var scheduler = new LunariumScheduler(
            new SingleServiceProvider(jobInstance),
            null);
        scheduler.ScheduleIntervalAsync<TriggeredAsyncJob>(intervalMinutes: 15, name: "sched-sync");

        scheduler.Start();
        try
        {
            await WaitUntilAsync(() => scheduler.GetJob("sched-sync")?.NextRun is not null, TimeSpan.FromSeconds(5));
            var jobSnapshot = scheduler.GetJob("sched-sync");
            Assert.NotNull(jobSnapshot);
            Assert.NotNull(jobSnapshot.NextRun);

            monitor.RegisterScheduledJobs(scheduler, TimeSpan.FromSeconds(90));
            monitor.StartReporting();

            await WaitUntilAsync(() => server.Registers.Count >= 1, TimeSpan.FromSeconds(5));
            Assert.True(server.Registers.TryDequeue(out var reg));
            Assert.NotNull(reg.InitialJobs);
            var registeredJob = Assert.Single(reg.InitialJobs);
            Assert.Equal("sched-sync", registeredJob.JobId);
            Assert.Equal(90, registeredJob.GracePeriodSeconds);
            Assert.Equal(jobSnapshot.NextRun, registeredJob.NextExpectedStartAt);

            await monitor.RunScheduledJobAsync(
                scheduler,
                ctx =>
                {
                    ctx.SetSummary("同步完成");
                    return Task.CompletedTask;
                },
                fallbackJobId: "sched-sync");

            await WaitUntilAsync(() => server.JobFinishes.Count >= 1, TimeSpan.FromSeconds(5));
            Assert.True(server.JobFinishes.TryDequeue(out var finish));
            Assert.Equal("sched-sync", finish.JobId);
            Assert.True(finish.Success);
            Assert.Equal("同步完成", finish.FormatInfo);
            Assert.Equal(jobSnapshot.NextRun, finish.NextExpectedStartAt);

            // 在调度器外调用且未传 fallbackJobId 时应明确抛 ArgumentException
            await Assert.ThrowsAsync<ArgumentException>(() =>
                monitor.RunScheduledJobAsync(scheduler, _ => Task.CompletedTask));
        }
        finally
        {
            scheduler.Stop();
        }
    }

    [Fact]
    public async Task ReportIncident_AndResolveIncident_TruncatesOverlongFields()
    {
        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();
        using var discordClient = new DiscordSocketClient();
        await using var monitor = new HealthMonitor(
            discordClient,
            TestLoggers.Create("IncidentTruncate"),
            new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = server.Port,
                AuthTokenFile = CreateTokenFile(dir.Path),
            },
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
            });

        monitor.StartReporting();
        await WaitUntilAsync(() => server.Registers.Count >= 1, TimeSpan.FromSeconds(5));

        monitor.ReportIncident(
            new string('c', 200),
            IncidentSeverity.Warning,
            new string('t', 300),
            new string('d', 1500),
            new string('k', 200));

        monitor.ResolveIncident("AI", "ai-key", "已恢复", "密钥重新加载成功");

        await WaitUntilAsync(() => server.Incidents.Count >= 2, TimeSpan.FromSeconds(5));
        var incidents = server.Incidents.ToArray();

        Assert.Equal(HealthProtoLimits.MaxKeyLength, incidents[0].Category.Length);
        Assert.Equal(HealthProtoLimits.MaxTitleLength, incidents[0].Title.Length);
        Assert.Equal(HealthProtoLimits.MaxDetailLength, incidents[0].Detail!.Length);
        Assert.Equal(HealthProtoLimits.MaxKeyLength, incidents[0].DedupeKey!.Length);
        Assert.False(incidents[0].Resolved);
        Assert.Equal(IncidentSeverity.Warning, incidents[0].Severity);

        Assert.Equal("AI", incidents[1].Category);
        Assert.Equal("ai-key", incidents[1].DedupeKey);
        Assert.True(incidents[1].Resolved);
        Assert.Equal(IncidentSeverity.Info, incidents[1].Severity);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class RecordingNotificationSender : IDiscordNotificationSender
    {
        public ConcurrentQueue<(ulong ChannelId, MessageComponent Component, AllowedMentions AllowedMentions)> ChannelMessages { get; } = new();
        public ConcurrentQueue<(ulong UserId, MessageComponent Component)> DirectMessages { get; } = new();

        public Task<IUserMessage?> SendChannelComponentAsync(
            ulong channelId,
            MessageComponent component,
            AllowedMentions? allowedMentions = null,
            CancellationToken cancellationToken = default)
        {
            ChannelMessages.Enqueue((channelId, component, allowedMentions ?? AllowedMentions.None));
            return Task.FromResult<IUserMessage?>(null);
        }

        public Task<bool> TryEditChannelComponentAsync(
            ulong channelId,
            ulong messageId,
            MessageComponent component,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> TrySendDirectMessageAsync(
            ulong userId,
            MessageComponent component,
            AllowedMentions? allowedMentions = null,
            CancellationToken cancellationToken = default)
        {
            DirectMessages.Enqueue((userId, component));
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingFallbackSink : IHealthFallbackSink
    {
        public ConcurrentQueue<(IncidentReportRequest Incident, HealthFallbackMode Mode, string? Reason)> IncidentFallbacks { get; } = new();
        public ConcurrentQueue<IncidentReportRequest> DeliveredRecoveries { get; } = new();
        public ConcurrentQueue<(JobFinishRequest JobFinish, HealthFallbackMode Mode, string? Reason)> JobFallbacks { get; } = new();
        public ConcurrentQueue<(string Endpoint, TimeSpan Duration)> UnreachableEvents { get; } = new();
        public ConcurrentQueue<(string Endpoint, TimeSpan Duration)> RecoveredEvents { get; } = new();

        public void OnIncidentFallback(string botId, int pid, string? systemdUnit, IncidentReportRequest incident, HealthFallbackMode mode, string? failureReason)
            => IncidentFallbacks.Enqueue((incident, mode, failureReason));

        public void OnIncidentDeliveredToMonitor(string botId, int pid, string? systemdUnit, IncidentReportRequest incident)
            => DeliveredRecoveries.Enqueue(incident);

        public void OnJobFailureFallback(string botId, int pid, string? systemdUnit, JobFinishRequest jobFinish, HealthFallbackMode mode, string? failureReason)
            => JobFallbacks.Enqueue((jobFinish, mode, failureReason));

        public void OnMonitorUnreachable(string botId, int pid, string? systemdUnit, string monitorEndpoint, TimeSpan unreachableDuration, string? lastError)
            => UnreachableEvents.Enqueue((monitorEndpoint, unreachableDuration));

        public void OnMonitorRecovered(string botId, int pid, string? systemdUnit, string monitorEndpoint, TimeSpan unreachableDuration)
            => RecoveredEvents.Enqueue((monitorEndpoint, unreachableDuration));
    }

    private sealed class SampleGuildConfig : IValidatableObject
    {
        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) => [];
    }

    private sealed class SampleBotConfig : BotConfig<SampleGuildConfig>;

    [Fact]
    public async Task HealthReporter_FallbackAndSentinelAndCrossRecoveryClosure_WorkEndToEnd()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero));
        var closedPort = TestPorts.GetFreeLoopbackPort();
        var sender = new RecordingNotificationSender();
        var opsNotifier = new OpsAlertNotifier(
            TestLoggers.Create("FallbackOps"),
            sender,
            new OpsAlertTarget(ChannelId: 777UL, PrimaryMaintainerId: 999UL, MentionMaintainerOnCritical: true, DirectMessageOnCritical: false),
            new OpsAlertOptions { DedupeWindow = TimeSpan.FromMinutes(10), MaxAlertsPerMinute = 10 },
            clock);

        var fallbackConfig = new HealthFallbackConfig
        {
            Enabled = true,
            ChannelId = 777UL,
            MinSeverity = IncidentSeverity.Error,
            MonitorUnreachableAlertSeconds = 120,
        };

        await using var fallbackSink = new HealthFallbackSink(
            TestLoggers.Create("FallbackSink"),
            opsNotifier,
            () => fallbackConfig);

        // 1. Monitor 不可达场景：Error/Critical Incident 与 Important Job 失败回退；Warning/Info 与普通 Job 不回退
        await using (var offlineReporter = new HealthReporter(
            new HealthConfig { Enabled = true, Host = "127.0.0.1", Port = closedPort, Fallback = fallbackConfig },
            TestLoggers.Create("OfflineReporter"),
            () => ("Connected", 10),
            new HealthReporterOptions
            {
                HttpTimeout = TimeSpan.FromMilliseconds(200),
                ShutdownTimeout = TimeSpan.FromMilliseconds(100),
                DrainOnStopTimeout = TimeSpan.FromMilliseconds(200),
                RegisterRetryInterval = TimeSpan.FromSeconds(10),
                TimeProvider = clock,
            },
            fallbackSink))
        {
            offlineReporter.Start();
            offlineReporter.EnqueueIncident("AI", IncidentSeverity.Warning, "仅警告", dedupeKey: "warn-only");
            offlineReporter.EnqueueIncident("AI", IncidentSeverity.Info, "仅提示", dedupeKey: "info-only");
            offlineReporter.EnqueueIncident("DB", IncidentSeverity.Error, "数据库抖动", "timeout", dedupeKey: "db-outage");
            offlineReporter.EnqueueJobFinish("normal-job", "e1", clock.GetUtcNow(), 100, success: false, important: false, errorMessage: "minor");
            offlineReporter.EnqueueJobFinish("critical-job", "e2", clock.GetUtcNow(), 500, success: false, important: true, errorMessage: "fatal");

            await WaitUntilAsync(() => sender.ChannelMessages.Count >= 2, TimeSpan.FromSeconds(5));
            await fallbackSink.DrainAsync(TimeSpan.FromSeconds(2));

            var msgs = sender.ChannelMessages.ToArray();
            Assert.Equal(2, msgs.Length);
            Assert.Contains(msgs, m => m.Component.Components.OfType<ContainerComponent>().Single().Components.OfType<TextDisplayComponent>().Any(t => t.Content.Contains("[P1][本地回退] 数据库抖动")));
            Assert.Contains(msgs, m => m.Component.Components.OfType<ContainerComponent>().Single().Components.OfType<TextDisplayComponent>().Any(t => t.Content.Contains("[P0][本地回退] 重要任务执行失败: critical-job")));
            Assert.True(opsNotifier.IsDedupeKeyActive("db-outage"));
        }

        // 2. Monitor 恢复后，ResolveIncident 成功送达 Monitor，本地同步补发恢复卡片关闭 db-outage
        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();
        await using (var onlineReporter = new HealthReporter(
            new HealthConfig { Enabled = true, Host = "127.0.0.1", Port = server.Port, AuthTokenFile = CreateTokenFile(dir.Path), Fallback = fallbackConfig },
            TestLoggers.Create("OnlineReporter"),
            () => ("Connected", 10),
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
                TimeProvider = clock,
            },
            fallbackSink))
        {
            onlineReporter.Start();
            await WaitUntilAsync(() => server.Registers.Count >= 1, TimeSpan.FromSeconds(5));

            onlineReporter.EnqueueIncident("DB", IncidentSeverity.Info, "数据库已恢复", "reconnected", dedupeKey: "db-outage", resolved: true);
            await WaitUntilAsync(() => server.Incidents.Count >= 1 && !opsNotifier.IsDedupeKeyActive("db-outage"), TimeSpan.FromSeconds(5));
            await fallbackSink.DrainAsync(TimeSpan.FromSeconds(2));

            var lastMsg = sender.ChannelMessages.Last();
            var container = Assert.Single(lastMsg.Component.Components.OfType<ContainerComponent>());
            Assert.Equal(Color.DarkGreen, container.AccentColor);
            Assert.Contains(container.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("[恢复][本地回退] 数据库已恢复"));
        }

        // 3. 反向哨兵：持续不可达超过阈值触发 1 次，恢复注册后触发 1 次恢复
        var sentinelSink = new RecordingFallbackSink();
        var sentinelClock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero));
        var sentinelPort = TestPorts.GetFreeLoopbackPort();
        var shouldAcceptRegister = false;
        await using var sentinelServer = new FakeHealthServer(authToken: null);
        sentinelServer.OnRegister = _ => shouldAcceptRegister
            ? new BotRegisterResponse { Success = true, AllocRunId = "run-ok", HeartbeatIntervalSeconds = 1, HeartbeatTimeoutSeconds = 10 }
            : new BotRegisterResponse { Success = false, Warning = "temporarily unavailable" };

        await using var sentinelReporter = new HealthReporter(
            new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = sentinelServer.Port,
                Fallback = new HealthFallbackConfig { Enabled = true, MonitorUnreachableAlertSeconds = 60 },
            },
            TestLoggers.Create("SentinelReporter"),
            () => ("Connected", 10),
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(80),
                TimeProvider = sentinelClock,
                MonitorUnreachableAlertSecondsOverride = 60,
            },
            sentinelSink);

        sentinelReporter.Start();
        await WaitUntilAsync(() => sentinelServer.Registers.Count >= 1, TimeSpan.FromSeconds(5));
        sentinelClock.Advance(TimeSpan.FromSeconds(65));
        await WaitUntilAsync(() => sentinelSink.UnreachableEvents.Count == 1, TimeSpan.FromSeconds(5));

        // 继续失败不应重复触发失联告警
        sentinelClock.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(200);
        Assert.Single(sentinelSink.UnreachableEvents);

        // 恢复注册后应触发 1 次恢复告警
        shouldAcceptRegister = true;
        await WaitUntilAsync(() => sentinelSink.RecoveredEvents.Count == 1, TimeSpan.FromSeconds(5));
        Assert.True(sentinelSink.RecoveredEvents.TryDequeue(out var recovered));
        Assert.True(recovered.Duration >= TimeSpan.FromSeconds(65));
        _ = sentinelPort;
    }

    [Fact]
    public async Task HealthMonitor_DirectLocalMode_AndDiContainerWiring_WorkCleanly()
    {
        var sink = new RecordingFallbackSink();
        using var discordClient = new DiscordSocketClient();
        await using (var directMonitor = new HealthMonitor(
            discordClient,
            TestLoggers.Create("DirectLocal"),
            new HealthConfig { Enabled = false, Fallback = new HealthFallbackConfig { Enabled = true } },
            reporterOptions: new HealthReporterOptions { BotIdOverride = "DirectBot", PidOverride = 777 },
            fallbackSink: sink))
        {
            directMonitor.ReportIncident("AI", IncidentSeverity.Error, "直连错误", "boom", "direct-key");
            Assert.Single(sink.IncidentFallbacks);
            Assert.True(sink.IncidentFallbacks.TryDequeue(out var incidentEntry));
            Assert.Equal(HealthFallbackMode.DirectLocal, incidentEntry.Mode);
            Assert.Equal("直连错误", incidentEntry.Incident.Title);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                directMonitor.RunJobAsync(
                    "direct-job",
                    _ => throw new InvalidOperationException("job failed"),
                    new HealthJobOptions { ImportantOnFailure = true }));

            Assert.True(sink.JobFallbacks.TryDequeue(out var jobEntry));
            Assert.Equal(HealthFallbackMode.DirectLocal, jobEntry.Mode);
            Assert.Equal("direct-job", jobEntry.JobFinish.JobId);
            Assert.True(jobEntry.JobFinish.Important);
        }

        // 标准 BotConfig<T> DI 装配测试：验证无循环依赖且干净释放
        using var dir = new TempDirectory();
        var configPath = Path.Combine(dir.Path, "appsettings.json");
        File.WriteAllText(configPath, """
            {
              "DeployerConfig": {
                "DeployerIds": [100000000000000001],
                "PrimaryMaintainerId": 100000000000000001,
                "LogChannelId": 100000000000000002,
                "AllowModifyByInteraction": false
              },
              "HealthConfig": {
                "Enabled": false,
                "Host": "127.0.0.1",
                "Port": 52000
              },
              "RpcConfig": {
                "Local": { "Enabled": false, "Host": "127.0.0.1", "Port": 52002 },
                "Remote": {}
              },
              "GuildConfigs": {}
            }
            """);

        var logger = TestLoggers.Create("DiWiring");
        var services = new ServiceCollection()
            .AddSingleton(logger)
            .AddSingleton(new ConfigLoader<SampleBotConfig>(logger, configPath))
            .AddDiscordSocketClient()
            .AddStatusNotifier()
            .AddHealthMonitor<SampleBotConfig>();

        await using var provider = new MiniSingletonServiceProvider(services);
        Assert.NotNull(provider.GetRequiredService<IDiscordNotificationSender>());
        Assert.NotNull(provider.GetRequiredService<Notifier>());
        Assert.NotNull(provider.GetRequiredService<IOpsAlertNotifier>());
        Assert.NotNull(provider.GetRequiredService<HealthMonitor>());
    }

    [Fact]
    public async Task HealthMonitor_RegisterJobs_AndMarkFailed_WorkForEnabledAndDirectLocalModes()
    {
        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();
        using var enabledClient = new DiscordSocketClient();
        await using (var monitor = new HealthMonitor(
            enabledClient,
            TestLoggers.Create("RegisterJobsEnabled"),
            new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = server.Port,
                AuthTokenFile = CreateTokenFile(dir.Path),
            },
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
            }))
        {
            var expectedStart = DateTimeOffset.UtcNow.AddSeconds(5);
            monitor.RegisterJobs(
            [
                new JobRegistrationSpec
                {
                    JobId = "archive-cycle",
                    DisplayName = "定时归档巡检",
                    NextExpectedStartAt = expectedStart,
                    GracePeriodSeconds = 180,
                }
            ]);
            monitor.StartReporting();

            await WaitUntilAsync(() => server.Registers.Count >= 1, TimeSpan.FromSeconds(5));
            Assert.True(server.Registers.TryDequeue(out var reg));
            Assert.NotNull(reg.InitialJobs);
            var job = Assert.Single(reg.InitialJobs);
            Assert.Equal("archive-cycle", job.JobId);
            Assert.Equal("定时归档巡检", job.DisplayName);
            Assert.Equal(180, job.GracePeriodSeconds);
            Assert.Equal(expectedStart, job.NextExpectedStartAt);

            // 非异常 MarkFailed（非 important）
            await monitor.RunJobAsync("archive-cycle", ctx =>
            {
                ctx.SetSummary("服 1/2 · 异常服 1");
                ctx.MarkFailed("GuildA 抓取失败", important: false);
                return Task.CompletedTask;
            });

            // 非异常 MarkFailed（important: true）
            await monitor.RunJobAsync("archive-cycle", ctx =>
            {
                ctx.SetSummary("服 0/2 · 异常服 2");
                ctx.MarkFailed("全部服务器失败", important: true);
                return Task.CompletedTask;
            });

            await WaitUntilAsync(() => server.JobFinishes.Count >= 2, TimeSpan.FromSeconds(5));
            var finishes = server.JobFinishes.ToArray();

            Assert.False(finishes[0].Success);
            Assert.False(finishes[0].Important);
            Assert.Equal("GuildA 抓取失败", finishes[0].ErrorMessage);
            Assert.Equal("服 1/2 · 异常服 1", finishes[0].FormatInfo);

            Assert.False(finishes[1].Success);
            Assert.True(finishes[1].Important);
            Assert.Equal("全部服务器失败", finishes[1].ErrorMessage);
            Assert.Equal("服 0/2 · 异常服 2", finishes[1].FormatInfo);
        }

        // DirectLocal 模式：important MarkFailed 触发 OnJobFailureFallback
        var sink = new RecordingFallbackSink();
        using var disabledClient = new DiscordSocketClient();
        await using (var directMonitor = new HealthMonitor(
            disabledClient,
            TestLoggers.Create("MarkFailedDirect"),
            new HealthConfig { Enabled = false, Fallback = new HealthFallbackConfig { Enabled = true } },
            reporterOptions: new HealthReporterOptions { BotIdOverride = "ArchiveBot", PidOverride = 888 },
            fallbackSink: sink))
        {
            await directMonitor.RunJobAsync("archive-cycle", ctx =>
            {
                ctx.SetSummary("服 0/1");
                ctx.MarkFailed("单服失败", important: false);
                return Task.CompletedTask;
            });
            Assert.Empty(sink.JobFallbacks);

            await directMonitor.RunJobAsync("archive-cycle", ctx =>
            {
                ctx.SetSummary("服 0/2");
                ctx.MarkFailed("全部服务器异常", important: true);
                return Task.CompletedTask;
            });
            var entry = Assert.Single(sink.JobFallbacks);
            Assert.Equal(HealthFallbackMode.DirectLocal, entry.Mode);
            Assert.False(entry.JobFinish.Success);
            Assert.True(entry.JobFinish.Important);
            Assert.Equal("全部服务器异常", entry.JobFinish.ErrorMessage);
        }
    }

    [Fact]
    public async Task HeadlessHealthMonitor_SendsCustomHeartbeatAndPanel_AndReSendsPanelAfterReRegister()
    {
        using var dir = new TempDirectory();
        await using var server = new FakeHealthServer();

        var needReRegisterOnce = 0;
        server.OnPanel = req =>
        {
            if (Interlocked.Exchange(ref needReRegisterOnce, 1) == 0)
            {
                return new HealthAckResponse { Accepted = false, NeedReRegister = true };
            }

            return new HealthAckResponse { Accepted = true };
        };

        var currentState = ("Connected", 12);
        await using var monitor = new HealthMonitor(
            TestLoggers.Create("HeadlessMonitor"),
            new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = server.Port,
                AuthTokenFile = CreateTokenFile(dir.Path),
                BotId = "Lunarium.Bot.PgSqlMonitor",
                SystemdUnit = "lunariumbot-pgsqlmonitor.service",
            },
            () => currentState,
            new HealthReporterOptions
            {
                MinHeartbeatIntervalSeconds = 1,
                RegisterRetryInterval = TimeSpan.FromMilliseconds(100),
            });

        monitor.AddConnectEventHandler(); // 无 Discord 客户端时应安全为空操作并启动上报
        await WaitUntilAsync(() => server.Heartbeats.Count >= 1, TimeSpan.FromSeconds(5));
        Assert.True(server.Heartbeats.TryDequeue(out var hb));
        Assert.Equal("Connected", hb.ConnectionState);
        Assert.Equal(12, hb.LatencyMs);

        monitor.ReportPanel(
            "pgsql-primary",
            "🐘 PostgreSQL 性能与健康监控面板",
            PanelStatusLevel.Ok,
            description: "运行正常",
            fields: [new PanelFieldSpec { Name = "TPS", Value = "42/s", Inline = true }]);

        // 首次触发 NeedReRegister -> 重注册 -> 重发（含重注册自动重放最新快照）
        await WaitUntilAsync(() => server.Registers.Count >= 2 && server.Panels.Count >= 2, TimeSpan.FromSeconds(5));
        Assert.All(server.Panels, p =>
        {
            Assert.Equal("pgsql-primary", p.PanelId);
            Assert.Equal("🐘 PostgreSQL 性能与健康监控面板", p.Title);
            Assert.Equal(PanelStatusLevel.Ok, p.StatusLevel);
        });

        await monitor.StopReportingAsync("GracefulShutdown");
        await WaitUntilAsync(() => server.Shutdowns.Count >= 1, TimeSpan.FromSeconds(3));
    }

    private sealed class MiniSingletonServiceProvider(IServiceCollection services) : IServiceProvider, IAsyncDisposable
    {
        private readonly Dictionary<Type, ServiceDescriptor> _descriptors = services
            .GroupBy(d => d.ServiceType)
            .ToDictionary(g => g.Key, g => g.Last());
        private readonly Dictionary<Type, object> _singletons = new();
        private readonly HashSet<Type> _resolving = [];

        public object? GetService(Type serviceType)
        {
            if (_singletons.TryGetValue(serviceType, out var existing))
            {
                return existing;
            }

            if (!_descriptors.TryGetValue(serviceType, out var descriptor))
            {
                return null;
            }

            if (!_resolving.Add(serviceType))
            {
                throw new InvalidOperationException($"检测到循环依赖: {serviceType.FullName}");
            }

            try
            {
                var created = descriptor.ImplementationInstance
                    ?? descriptor.ImplementationFactory?.Invoke(this)
                    ?? throw new InvalidOperationException($"不支持的描述符: {serviceType.FullName}");
                _singletons[serviceType] = created;
                return created;
            }
            finally
            {
                _resolving.Remove(serviceType);
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var instance in _singletons.Values.Reverse().Distinct())
            {
                if (instance is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync();
                }
                else if (instance is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
    }
}
