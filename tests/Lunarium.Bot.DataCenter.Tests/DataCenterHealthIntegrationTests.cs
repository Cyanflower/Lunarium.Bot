using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Discord;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.Database;
using Lunarium.Bot.DataCenter.DataFetcher;
using Lunarium.Bot.DataCenter.DataProcess;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Scheduler;
using Lunarium.Bot.DataCenter.UrlSignedInfoCache;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using Lunarium.Logging.Extensions;
using Lunarium.Scheduler;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.Tests;

public sealed class DataCenterHealthIntegrationTests
{
    private const string AuthToken = "datacenter-health-test-token";

    private sealed class FakeMonitorServer : IAsyncDisposable
    {
        private readonly LocalHttpServer _server;
        private int _runSeq;

        public int Port { get; }
        public ConcurrentQueue<BotRegisterRequest> Registers { get; } = new();
        public ConcurrentQueue<JobStartRequest> JobStarts { get; } = new();
        public ConcurrentQueue<JobFinishRequest> JobFinishes { get; } = new();
        public ConcurrentQueue<IncidentReportRequest> Incidents { get; } = new();
        public ConcurrentQueue<BotShutdownRequest> Shutdowns { get; } = new();

        public FakeMonitorServer(ILogger logger)
        {
            Port = GetFreeLoopbackPort();
            _server = new LocalHttpServer(logger, new LocalHttpServerOptions
            {
                Port = Port,
                AuthToken = AuthToken,
            });

            _server.MapPost(
                HealthProtoRoutes.Register,
                HealthProtoJson.Context.BotRegisterRequest,
                HealthProtoJson.Context.BotRegisterResponse,
                (req, _) =>
                {
                    Registers.Enqueue(req);
                    return Task.FromResult(RpcResult<BotRegisterResponse>.Ok(new BotRegisterResponse
                    {
                        Success = true,
                        AllocRunId = $"dc-run-{Interlocked.Increment(ref _runSeq)}",
                        HeartbeatIntervalSeconds = 5,
                        HeartbeatTimeoutSeconds = 30,
                    }));
                });

            _server.MapPost(
                HealthProtoRoutes.Heartbeat,
                HealthProtoJson.Context.HeartbeatRequest,
                HealthProtoJson.Context.HealthAckResponse,
                (_, _) => Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true })));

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
                    return Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true }));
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

    private sealed class RecordingDataCenterHealthReporter : IDataCenterHealthReporter
    {
        public record IncidentCall(string Category, IncidentSeverity Severity, string Title, string? Detail, string? DedupeKey, bool Resolved);

        public ConcurrentQueue<IncidentCall> Incidents { get; } = new();
        private readonly ConcurrentDictionary<string, byte> _activeKeys = new(StringComparer.Ordinal);

        public void RegisterScheduledJobs(LunariumScheduler scheduler, TimeSpan? defaultGracePeriod = null)
        {
        }

        public async Task RunScheduledJobAsync(
            LunariumScheduler? scheduler,
            Func<HealthJobContext, Task> action,
            HealthJobOptions? options = null,
            string? fallbackJobId = null,
            CancellationToken cancellationToken = default)
        {
            var jobId = fallbackJobId ?? "unknown";
            var ctx = new HealthJobContext(
                jobId,
                execId: "test-exec",
                startedAt: DateTimeOffset.UtcNow,
                isImportant: options?.ImportantOnFailure ?? false,
                nextExpectedStartAt: options?.NextExpectedStartAt,
                hasExplicitNextExpectedStart: options?.NextExpectedStartAt is not null);
            await action(ctx);
        }

        public void ReportIncident(
            string category,
            IncidentSeverity severity,
            string title,
            string? detail = null,
            string? dedupeKey = null)
        {
            if (!string.IsNullOrWhiteSpace(category) && !string.IsNullOrWhiteSpace(dedupeKey))
            {
                _activeKeys[$"{category}:{dedupeKey}"] = 1;
            }

            Incidents.Enqueue(new IncidentCall(category, severity, title, detail, dedupeKey, Resolved: false));
        }

        public void ResolveIncidentIfActive(
            string category,
            string dedupeKey,
            string title,
            string? detail = null)
        {
            if (!_activeKeys.TryRemove($"{category}:{dedupeKey}", out _))
            {
                return;
            }

            Incidents.Enqueue(new IncidentCall(category, IncidentSeverity.Info, title, detail, dedupeKey, Resolved: true));
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description, int timeoutMs = 5000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"等待超时: {description}");
    }

    private static ILogger CreateLogger() =>
        new LoggerBuilder().SetLoggerName($"DataCenterHealthTests-{Guid.NewGuid():N}").Build();

    private static (string Dir, DataCenterConfigLoader Loader) CreateTempConfig(ILogger logger)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dc-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var pwFile = Path.Combine(dir, "db.secret");
        File.WriteAllText(pwFile, "dummy-test-password");

        var cfgPath = Path.Combine(dir, "appsettings.json");
        var cfg = new DataCenterConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [100000000000000001UL],
                PrimaryMaintainerId = 100000000000000001UL,
                LogChannelId = 100000000000000002UL,
                BotTokenEnvVar = DataCenterConfig.DefaultBotTokenEnvVar,
            },
            Database = new DatabaseConfig
            {
                Host = "127.0.0.1",
                Port = 52001,
                Database = "LunariumBot.NET.DB",
                Username = "LunariumBot.NET",
                PasswordFile = pwFile,
                SslMode = "Require",
            },
            GuildConfigs = new Dictionary<ulong, DataCenterGuildConfig>
            {
                [100000000000000010UL] = new()
                {
                    AdminRoleIds = [100000000000000011UL],
                    EnableScan = true,
                    ValidChannels = new Dictionary<string, ulong>
                    {
                        ["作品区"] = 100000000000000020UL,
                    },
                },
            },
        };
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(cfg, JsonConfigOptions.Write));
        return (dir, new DataCenterConfigLoader(logger, cfgPath));
    }

    [Fact]
    public async Task EndToEnd_RegistersAllSevenJobs_ReportsJobLifecycle_DedupsIncidents_AndSendsShutdown()
    {
        var logger = CreateLogger();
        var dir = Path.Combine(Path.GetTempPath(), $"dc-hm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var tokenFile = Path.Combine(dir, "rpc.token");
        File.WriteAllText(tokenFile, AuthToken);

        await using var server = new FakeMonitorServer(logger);
        using var sp = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(sp, logger.ToMicrosoftLogger("Scheduler"));
        var healthConfig = new HealthConfig
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = server.Port,
            AuthTokenFile = tokenFile,
            BotId = "Lunarium.Bot.DataCenter",
        };
        await using var monitor = new HealthMonitor(logger, healthConfig, () => ("Connected", 42));
        var reporter = new DataCenterHealthReporter(monitor);

        try
        {
            DataCenterBotService.ConfigureSchedulerJobs(scheduler);
            scheduler.Start();

            await WaitUntilAsync(
                () =>
                {
                    var jobs = scheduler.GetJobs();
                    return jobs.Count == 7 && jobs.All(j => j.NextRun is not null);
                },
                "等待 7 个调度任务计算初始 NextRun");

            reporter.RegisterScheduledJobs(scheduler, TimeSpan.FromMinutes(5));
            monitor.StartReporting();

            await WaitUntilAsync(() => !server.Registers.IsEmpty, "等待 BotRegisterRequest");
            Assert.True(server.Registers.TryDequeue(out var reg));
            Assert.NotNull(reg!.InitialJobs);
            Assert.Equal(7, reg.InitialJobs!.Count);

            var expectedNames = new[]
            {
                FullSyncAsyncJob.JobName,
                FullDeepSyncAsyncJob.JobName,
                AnalysisAsyncJob.JobName,
                UrlSignedInfoCacheSyncAsyncJob.JobName,
                SyncMembersAndRolesJob.JobName,
                UrlSignedInfoCacheCheckAsyncJob.JobName,
                ActiveThreadPollJob.JobName,
            };

            foreach (var name in expectedNames)
            {
                var spec = Assert.Single(reg.InitialJobs, j => j.JobId == name);
                Assert.NotNull(spec.NextExpectedStartAt);
                Assert.Equal(300, spec.GracePeriodSeconds);
            }

            // 正常任务生命周期
            await reporter.RunScheduledJobAsync(
                scheduler,
                ctx =>
                {
                    ctx.SetSummary("处理 12 条");
                    return Task.CompletedTask;
                },
                new HealthJobOptions
                {
                    DisplayName = ActiveThreadPollJob.JobName,
                    Timeout = TimeSpan.FromMinutes(5),
                    GracePeriod = TimeSpan.FromMinutes(3),
                },
                fallbackJobId: ActiveThreadPollJob.JobName);

            // 失败任务（Important = true）
            await reporter.RunScheduledJobAsync(
                scheduler,
                ctx =>
                {
                    ctx.SetSummary("失败 1 服");
                    ctx.MarkFailed("模拟推送失败", important: true);
                    return Task.CompletedTask;
                },
                new HealthJobOptions
                {
                    DisplayName = AnalysisAsyncJob.JobName,
                    Timeout = TimeSpan.FromMinutes(20),
                    GracePeriod = TimeSpan.FromMinutes(5),
                    ImportantOnFailure = true,
                },
                fallbackJobId: AnalysisAsyncJob.JobName);

            await WaitUntilAsync(() => server.JobStarts.Count >= 2 && server.JobFinishes.Count >= 2, "等待 JobStart/JobFinish");

            var okFinish = Assert.Single(server.JobFinishes, f => f.JobId == ActiveThreadPollJob.JobName);
            Assert.True(okFinish.Success);
            Assert.Equal("处理 12 条", okFinish.FormatInfo);
            Assert.NotNull(okFinish.NextExpectedStartAt);

            var failFinish = Assert.Single(server.JobFinishes, f => f.JobId == AnalysisAsyncJob.JobName);
            Assert.False(failFinish.Success);
            Assert.True(failFinish.Important);
            Assert.Equal("模拟推送失败", failFinish.ErrorMessage);

            // 活跃键去重：未激活不发恢复；激活后只发一次恢复
            reporter.ResolveIncidentIfActive("Cache", "never-opened", "不应发送");
            reporter.ReportIncident("Cache", IncidentSeverity.Warning, "缓存重试溢出", "详情", "overflow-key");
            reporter.ResolveIncidentIfActive("Cache", "overflow-key", "已恢复");
            reporter.ResolveIncidentIfActive("Cache", "overflow-key", "重复恢复不应发送");

            await WaitUntilAsync(() => server.Incidents.Count >= 2, "等待 Incident 上报");
            await Task.Delay(200);
            var incidents = server.Incidents.ToArray();
            Assert.Equal(2, incidents.Length);
            Assert.Single(incidents, i => i.DedupeKey == "overflow-key" && !i.Resolved && i.Severity == IncidentSeverity.Warning);
            Assert.Single(incidents, i => i.DedupeKey == "overflow-key" && i.Resolved);

            // 优雅停机报备
            await monitor.StopReportingAsync("GracefulShutdown", CancellationToken.None);
            await WaitUntilAsync(() => !server.Shutdowns.IsEmpty, "等待 BotShutdownRequest");
            Assert.True(server.Shutdowns.TryPeek(out var shutdown));
            Assert.Equal("GracefulShutdown", shutdown!.Reason);
        }
        finally
        {
            scheduler.Stop();
            if (logger is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task UrlSignedInfoCacheService_ReportsOverflowWhenAllBucketsRun_AndResolvesOnDailySync()
    {
        var logger = CreateLogger();
        var reporter = new RecordingDataCenterHealthReporter();
        var service = new UrlSignedInfoCacheService(logger, reporter);

        try
        {
            // 推进计划锚点超过 24 小时并消费所有桶
            var planTimeField = typeof(UrlSignedInfoCacheService)
                .GetField("_planTime", BindingFlags.Instance | BindingFlags.NonPublic)!;
            planTimeField.SetValue(service, DateTimeOffset.UtcNow.AddHours(-25));
            _ = service.HourlyCheck();

            var ok = service.RequeueToNextBucket([new UrlSignedInfo("https://cdn.discordapp.com/attachments/1/2/test.png?ex=6a000000&is=69ff0000&hm=abc", 1, 2)]);
            Assert.False(ok);

            var warn = Assert.Single(reporter.Incidents, i => !i.Resolved);
            Assert.Equal("Cache", warn.Category);
            Assert.Equal(IncidentSeverity.Warning, warn.Severity);
            Assert.Equal("url-cache-requeue-overflow", warn.DedupeKey);

            // DailySync 重建计划后应自动恢复
            service.DailySync([]);
            var resolved = Assert.Single(reporter.Incidents, i => i.Resolved);
            Assert.Equal("url-cache-requeue-overflow", resolved.DedupeKey);
        }
        finally
        {
            if (logger is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task DataProcessService_And_Listener_ReportDbImmediately_AndNonDbAfterThreshold()
    {
        var logger = CreateLogger();
        var (dir, loader) = CreateTempConfig(logger);
        var reporter = new RecordingDataCenterHealthReporter();
        using var client = new DiscordSocketClient();
        await using var executor = RateLimitedExecutor.CreateSmoothPerRequest(1, 10, 16);
        using var db = new DatabaseService(logger, loader);
        AsyncRetryPolicy retryPolicy = Policy.Handle<Exception>().WaitAndRetryAsync(0, _ => TimeSpan.Zero);

        await using var tracker = new ThreadActivityTracker(logger, reporter, storageDirectory: dir);
        var processService = new DataProcessService(
            logger, loader, db, client, null, executor, new RequestOptions(), retryPolicy, retryPolicy, reporter);
        var listener = new Listener(logger, client, loader, processService, tracker, executor, retryPolicy, reporter);

        try
        {
            // DataProcessService: IsDatabaseException 识别直接与嵌套异常
            Assert.True(DataProcessService.IsDatabaseException(new TimeoutException("timeout")));
            Assert.True(DataProcessService.IsDatabaseException(new InvalidOperationException("wrap", new SocketException())));
            Assert.False(DataProcessService.IsDatabaseException(new InvalidOperationException("logic")));

            // DB 异常立即上报并可恢复
            processService.RecordProcessFailure("InsertMessage", new TimeoutException("db timeout"));
            Assert.Single(reporter.Incidents, i => i.DedupeKey == "dataprocess-db" && !i.Resolved);
            processService.RecordProcessSuccess();
            Assert.Single(reporter.Incidents, i => i.DedupeKey == "dataprocess-db" && i.Resolved);

            // 非 DB 异常连续 3 次上报，成功后重置并恢复
            processService.RecordProcessFailure("Op1", new InvalidOperationException("e1"));
            processService.RecordProcessFailure("Op2", new InvalidOperationException("e2"));
            Assert.DoesNotContain(reporter.Incidents, i => i.DedupeKey == "dataprocess-errors");
            processService.RecordProcessFailure("Op3", new InvalidOperationException("e3"));
            Assert.Single(reporter.Incidents, i => i.DedupeKey == "dataprocess-errors" && !i.Resolved);
            processService.RecordProcessSuccess();
            Assert.Single(reporter.Incidents, i => i.DedupeKey == "dataprocess-errors" && i.Resolved);

            // Listener: DB 立即报 listener-db，非 DB 连续 3 次报 listener-event-errors
            listener.RecordListenerFailure("MessageReceived", new SocketException());
            Assert.Single(reporter.Incidents, i => i.DedupeKey == "listener-db" && !i.Resolved);
            listener.RecordListenerSuccess();
            Assert.Single(reporter.Incidents, i => i.DedupeKey == "listener-db" && i.Resolved);

            listener.RecordListenerFailure("ThreadCreated", new InvalidOperationException("l1"));
            listener.RecordListenerFailure("ThreadCreated", new InvalidOperationException("l2"));
            Assert.DoesNotContain(reporter.Incidents, i => i.DedupeKey == "listener-event-errors");
            listener.RecordListenerFailure("ThreadCreated", new InvalidOperationException("l3"));
            Assert.Single(reporter.Incidents, i => i.DedupeKey == "listener-event-errors" && !i.Resolved);
            listener.RecordListenerSuccess();
            Assert.Single(reporter.Incidents, i => i.DedupeKey == "listener-event-errors" && i.Resolved);

            // ThreadActivityTracker: 接线与 FlushAsync 正常
            tracker.Add(123456789UL);
            await tracker.FlushAsync();
            Assert.Equal(1, tracker.Count);
            tracker.Clear();
            await tracker.FlushAsync();
        }
        finally
        {
            if (logger is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ConfigureSchedulerJobs_DisablingUrlRefreshJob_RegistersOnlyFiveJobs()
    {
        var logger = CreateLogger();
        using var sp = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(sp, logger.ToMicrosoftLogger("Scheduler"));

        try
        {
            DataCenterBotService.ConfigureSchedulerJobs(scheduler, enableUrlRefreshJob: false);
            var jobNames = scheduler.GetJobs().Select(j => j.Name).ToHashSet(StringComparer.Ordinal);

            Assert.Equal(5, jobNames.Count);
            Assert.Contains(FullSyncAsyncJob.JobName, jobNames);
            Assert.Contains(FullDeepSyncAsyncJob.JobName, jobNames);
            Assert.Contains(AnalysisAsyncJob.JobName, jobNames);
            Assert.Contains(SyncMembersAndRolesJob.JobName, jobNames);
            Assert.Contains(ActiveThreadPollJob.JobName, jobNames);
            Assert.DoesNotContain(UrlSignedInfoCacheSyncAsyncJob.JobName, jobNames);
            Assert.DoesNotContain(UrlSignedInfoCacheCheckAsyncJob.JobName, jobNames);
        }
        finally
        {
            scheduler.Stop();
            if (logger is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }
        }
    }
}
