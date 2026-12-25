using System.Collections.Concurrent;
using System.Text.Json;

using Discord.WebSocket;

using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.Health;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Archive.Notifier;
using Lunarium.Bot.Archive.Rpc;
using Lunarium.Bot.Archive.Tests.TestSupport;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Storage;

using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Archive.Tests.Health;

public sealed class ArchiveHealthIntegrationTests
{
    private const string AuthToken = "archive-health-test-token";

    private sealed class FakeMonitorServer : IAsyncDisposable
    {
        private readonly LocalHttpServer _server;
        private int _runSeq;

        public int Port { get; }
        public ConcurrentQueue<BotRegisterRequest> Registers { get; } = new();
        public ConcurrentQueue<HeartbeatRequest> Heartbeats { get; } = new();
        public ConcurrentQueue<JobStartRequest> JobStarts { get; } = new();
        public ConcurrentQueue<JobFinishRequest> JobFinishes { get; } = new();
        public ConcurrentQueue<IncidentReportRequest> Incidents { get; } = new();
        public ConcurrentQueue<BotShutdownRequest> Shutdowns { get; } = new();

        public FakeMonitorServer()
        {
            Port = TestPorts.GetFreeLoopbackPort();
            _server = new LocalHttpServer(TestLoggers.Create("FakeMonitor"), new LocalHttpServerOptions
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
                        AllocRunId = $"archive-run-{Interlocked.Increment(ref _runSeq)}",
                        HeartbeatIntervalSeconds = 5,
                        HeartbeatTimeoutSeconds = 30,
                    }));
                });

            _server.MapPost(
                HealthProtoRoutes.Heartbeat,
                HealthProtoJson.Context.HeartbeatRequest,
                HealthProtoJson.Context.HealthAckResponse,
                (req, _) =>
                {
                    Heartbeats.Enqueue(req);
                    return Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true }));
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
    public void ArchiveRunSummary_FormatsSummaryAndDetectsPartialAndTotalFailures()
    {
        var ok = new ArchiveRunSummary(
            ConfiguredGuildCount: 2,
            ProcessedGuildCount: 2,
            MissingGuildCount: 0,
            FailedGuildCount: 0,
            TotalActiveThreads: 612,
            ArchivedSucceeded: 5,
            ArchivedFailed: 0,
            PriorityArchivedCount: 1,
            PinnedChangeCount: 2,
            ExpiredUnlockedCount: 3,
            GuildErrors: []);
        Assert.False(ok.HasGuildFailure);
        Assert.False(ok.AllGuildsFailed);
        Assert.Equal("服 2/2 · 活跃 612 · 归档 5/5 (优先 1) · 置顶变动 2 · 解锁 3", ok.BuildFormatInfo());

        var partial = ok with
        {
            ProcessedGuildCount = 1,
            FailedGuildCount = 1,
            MissingGuildCount = 0,
            GuildErrors = ["服A: HttpException"],
        };
        Assert.True(partial.HasGuildFailure);
        Assert.False(partial.AllGuildsFailed);
        Assert.Contains("异常服 1", partial.BuildFormatInfo());
        Assert.Equal("服A: HttpException", partial.BuildFailureSummary());

        var allFailed = partial with
        {
            ProcessedGuildCount = 0,
            FailedGuildCount = 2,
            GuildErrors = ["E1", "E2", "E3", "E4"],
        };
        Assert.True(allFailed.HasGuildFailure);
        Assert.True(allFailed.AllGuildsFailed);
        Assert.Contains("其余 1 个省略", allFailed.BuildFailureSummary());
    }

    [Fact]
    public async Task ArchiveHealthReporter_EndToEndLoopback_CoversRegisterJobIncidentResolveAndShutdown()
    {
        using var dir = new TempDirectory();
        var tokenPath = dir.WriteFile("health.token", AuthToken);
        await using var server = new FakeMonitorServer();
        using var discordClient = new DiscordSocketClient();
        await using var healthMonitor = new HealthMonitor(
            discordClient,
            TestLoggers.Create("ArchiveLoopback"),
            new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = server.Port,
                AuthTokenFile = tokenPath,
                BotId = "Lunarium.Bot.Archive.Test",
            });

        var reporter = new ArchiveHealthReporter(healthMonitor);

        reporter.RegisterJobs(
        [
            new JobRegistrationSpec
            {
                JobId = ArchiverManager.CycleJobId,
                DisplayName = ArchiverManager.CycleDisplayName,
                NextExpectedStartAt = DateTimeOffset.UtcNow.AddSeconds(5),
                GracePeriodSeconds = (int)ArchiverManager.JobGracePeriod.TotalSeconds,
            }
        ]);
        healthMonitor.StartReporting();

        await WaitUntilAsync(() => server.Registers.Count >= 1 && server.Heartbeats.Count >= 1, TimeSpan.FromSeconds(5));
        Assert.True(server.Registers.TryDequeue(out var reg));
        Assert.Equal("Lunarium.Bot.Archive.Test", reg.BotId);
        Assert.NotNull(reg.InitialJobs);
        Assert.Equal(ArchiverManager.CycleJobId, Assert.Single(reg.InitialJobs).JobId);

        // 1. 成功周期 Job
        await reporter.RunJobAsync(ArchiverManager.CycleJobId, ctx =>
        {
            ctx.SetSummary("服 1/1 · 活跃 10 · 归档 0/0 (优先 0) · 置顶变动 0 · 解锁 0");
            ctx.SetNextExpectedStart(DateTimeOffset.UtcNow.AddMinutes(10));
            return Task.CompletedTask;
        });

        // 2. 非异常 MarkFailed（全部服失败 -> Important = true）
        await reporter.RunJobAsync(ArchiverManager.CycleJobId, ctx =>
        {
            ctx.SetSummary("服 0/1 · 异常服 1");
            ctx.MarkFailed("全部服务器失败", important: true);
            return Task.CompletedTask;
        });

        // 3. ResolveIncidentIfActive 仅在键活跃时发送恢复
        reporter.ResolveIncidentIfActive("Archive", "safety-limit:100", "不应该发出");
        reporter.ReportIncident("Archive", IncidentSeverity.Error, "触发安全围栏", "超过阈值", "safety-limit:100");
        reporter.ResolveIncidentIfActive("Archive", "safety-limit:100", "安全围栏已解除");
        reporter.ResolveIncidentIfActive("Archive", "safety-limit:100", "重复恢复不应发出");

        await WaitUntilAsync(() => server.JobFinishes.Count >= 2 && server.Incidents.Count >= 2, TimeSpan.FromSeconds(5));
        await healthMonitor.StopReportingAsync("GracefulShutdown");

        var finishes = server.JobFinishes.ToArray();
        Assert.True(finishes[0].Success);
        Assert.False(finishes[1].Success);
        Assert.True(finishes[1].Important);
        Assert.Equal("全部服务器失败", finishes[1].ErrorMessage);

        var incidents = server.Incidents.ToArray();
        Assert.Equal(2, incidents.Length);
        Assert.False(incidents[0].Resolved);
        Assert.Equal(IncidentSeverity.Error, incidents[0].Severity);
        Assert.Equal("safety-limit:100", incidents[0].DedupeKey);
        Assert.True(incidents[1].Resolved);
        Assert.Equal("安全围栏已解除", incidents[1].Title);

        Assert.True(server.Shutdowns.TryDequeue(out var shutdown));
        Assert.Equal("GracefulShutdown", shutdown.Reason);
    }

    [Fact]
    public async Task ArchiveCoreContainer_ResolvesWithoutCyclesAndDisposesCleanly()
    {
        using var dir = new TempDirectory();
        var configPath = dir.WriteFile("appsettings.json", """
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
                "Local": {
                  "Enabled": false,
                  "Host": "127.0.0.1",
                  "Port": 52002
                },
                "Remote": {}
              },
              "GuildConfigs": {
                "100000000000000003": {
                  "ArchiveLimit": 970,
                  "PinnedMonitoringChannelIds": [],
                  "StaffChannelId": 0,
                  "AuditLogChannelId": 0,
                  "DashboardChannelId": 0,
                  "StaffRoleIds": []
                }
              },
              "IntervalMin": 10
            }
            """);

        var logger = TestLoggers.Create("ArchiveDiWiring");
        var services = new ServiceCollection()
            .AddSingleton(new ConfigLoader<ArchiveConfig>(logger, configPath))
            .AddDiscordSocketClient();

        await using var provider = ArchiveBotService
            .RegisterArchiveCoreServices(services, logger, storageDirectory: dir.Path)
            .BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IDiscordNotificationSender>());
        Assert.NotNull(provider.GetRequiredService<IOpsAlertNotifier>());
        Assert.NotNull(provider.GetRequiredService<HealthMonitor>());
        Assert.NotNull(provider.GetRequiredService<IArchiveHealthReporter>());
        Assert.NotNull(provider.GetRequiredService<KeyValueStore>());
        Assert.NotNull(provider.GetRequiredService<NotifierManager>());
        Assert.NotNull(provider.GetRequiredService<PinnedMonitoring>());
        Assert.NotNull(provider.GetRequiredService<ArchiveOperationService>());
        Assert.NotNull(provider.GetRequiredService<ArchiverManager>());
        Assert.NotNull(provider.GetRequiredService<ArchiveRpcServer>());
    }

    [Fact]
    public void AppsettingsTemplate_DeserializesStrictlyAndValidatesCleanly()
    {
        var templatePath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "appsettings.template.json"));
        Assert.True(File.Exists(templatePath), $"未找到模板文件: {templatePath}");

        var json = File.ReadAllText(templatePath);
        var config = JsonSerializer.Deserialize<ArchiveConfig>(json, JsonConfigOptions.Read);
        Assert.NotNull(config);
        Assert.False(config.HealthConfig.Enabled);
        Assert.Equal(HealthConfig.DefaultAuthTokenEnvVar, config.HealthConfig.AuthTokenEnvVar);
        Assert.Empty(ConfigLoader<ArchiveConfig>.Validate(config));
    }
}
