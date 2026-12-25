using System.Collections.Concurrent;

using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Proto.Health;
using Lunarium.Bot.Ticket.Health;
using Lunarium.Bot.Ticket.Model;
using Lunarium.Bot.Ticket.Tests.TestSupport;
using Lunarium.Bot.Ticket.TicketService;

using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Ticket.Tests.Health;

public sealed class TicketHealthIntegrationTests
{
    private const string AuthToken = "ticket-health-test-token";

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
                        AllocRunId = $"ticket-run-{Interlocked.Increment(ref _runSeq)}",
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

    private sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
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

    private static ConfigLoader<TicketConfig> CreateConfigLoader(TempDirectory dir)
    {
        var path = dir.WriteFile("appsettings.json", """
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
              "AiConfig": {
                "Enabled": false,
                "BaseUrl": "https://api.deepseek.com",
                "DefaultModel": "deepseek-flash",
                "ReasoningEffort": "None",
                "RequestTimeoutSeconds": 30,
                "MaxRetries": 1
              },
              "RpcConfig": {
                "Local": null,
                "Remote": {}
              },
              "GuildConfigs": {
                "100000000000000003": {
                  "AllowManageTicketAdminRoleIds": [],
                  "AllowTicketRoleIds": [],
                  "EntryPaneChannel": 100000000000000031,
                  "NotifierChannel": 100000000000000032,
                  "TicketLogChannel": 100000000000000033,
                  "TicketCategory": 100000000000000034,
                  "EnableTicketCd": false,
                  "TicketCd": 0,
                  "AutoApproveHours": 0,
                  "EnableAutoSoothe": false,
                  "SootheDelayMinutes": 0,
                  "ArchiveDeleteCountdownSeconds": 60,
                  "EntryPaneMessageId": 0
                }
              }
            }
            """);
        return new ConfigLoader<TicketConfig>(TestLoggers.Create("TicketDiCfg"), path);
    }

    [Fact]
    public async Task TicketHealthReporter_EndToEndLoopback_CoversRegisterJobIncidentResolveAndShutdown()
    {
        using var dir = new TempDirectory();
        var tokenPath = dir.WriteFile("health.token", AuthToken);
        await using var server = new FakeMonitorServer();
        using var discordClient = new DiscordSocketClient();
        await using var healthMonitor = new HealthMonitor(
            discordClient,
            TestLoggers.Create("TicketLoopback"),
            new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = server.Port,
                AuthTokenFile = tokenPath,
                BotId = "Lunarium.Bot.Ticket.Test",
            });

        var reporter = new TicketHealthReporter(healthMonitor);
        reporter.RegisterJobs(
        [
            new JobRegistrationSpec
            {
                JobId = TicketMaintenanceService.MaintenanceJobId,
                DisplayName = TicketMaintenanceService.MaintenanceDisplayName,
                NextExpectedStartAt = DateTimeOffset.UtcNow.AddSeconds(15),
                GracePeriodSeconds = (int)TicketMaintenanceService.JobGracePeriod.TotalSeconds,
            }
        ]);
        healthMonitor.StartReporting();

        await WaitUntilAsync(() => server.Registers.Count >= 1 && server.Heartbeats.Count >= 1, TimeSpan.FromSeconds(5));
        Assert.True(server.Registers.TryDequeue(out var reg));
        Assert.Equal("Lunarium.Bot.Ticket.Test", reg.BotId);
        Assert.Equal(TicketMaintenanceService.MaintenanceJobId, Assert.Single(reg.InitialJobs!).JobId);

        await reporter.RunJobAsync(TicketMaintenanceService.MaintenanceJobId, ctx =>
        {
            ctx.SetSummary("自动通过 0/0 · 自动安抚 0");
            ctx.SetNextExpectedStart(DateTimeOffset.UtcNow.AddMinutes(5));
            return Task.CompletedTask;
        });

        await reporter.RunJobAsync(TicketMaintenanceService.MaintenanceJobId, ctx =>
        {
            ctx.SetSummary("自动通过 0/1 · 自动安抚 0 · 失败 1");
            ctx.MarkFailed("自动通过失败 1 个，自动安抚失败 0 个", important: false);
            return Task.CompletedTask;
        });

        reporter.ResolveIncidentIfActive("AI", "ai-auth", "不应发送");
        reporter.ReportIncident("AI", IncidentSeverity.Error, "LLM 鉴权失败", "401", "ai-auth");
        reporter.ResolveIncidentIfActive("AI", "ai-auth", "LLM 鉴权已恢复");
        reporter.ResolveIncidentIfActive("AI", "ai-auth", "重复恢复不应发送");

        await WaitUntilAsync(() => server.JobFinishes.Count >= 2 && server.Incidents.Count >= 2, TimeSpan.FromSeconds(5));
        await healthMonitor.StopReportingAsync("GracefulShutdown");

        var finishes = server.JobFinishes.ToArray();
        Assert.True(finishes[0].Success);
        Assert.False(finishes[1].Success);
        Assert.False(finishes[1].Important);

        var incidents = server.Incidents.ToArray();
        Assert.Equal(2, incidents.Length);
        Assert.False(incidents[0].Resolved);
        Assert.Equal(IncidentSeverity.Error, incidents[0].Severity);
        Assert.Equal("ai-auth", incidents[0].DedupeKey);
        Assert.True(incidents[1].Resolved);

        Assert.True(server.Shutdowns.TryDequeue(out var shutdown));
        Assert.Equal("GracefulShutdown", shutdown.Reason);
    }

    [Fact]
    public async Task TicketMaintenanceService_OptionA_JobsAndOnDemandDeletionsWorkWithoutIdleNoise()
    {
        using var dir = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var reporter = new RecordingTicketHealthReporter();
        var configLoader = CreateConfigLoader(dir);
        var logger = TestLoggers.Create("Maint");
        using var client = new DiscordSocketClient();
        var localData = new TicketLocalData(logger, dir.Path, reporter);
        var cooldowns = new TicketCooldownStore(logger, localData, reporter);
        await using var ticketManager = new TicketManager(logger, localData, cooldowns, reporter, dir.Path);
        await ticketManager.InitializeAsync();
        var deletions = new TicketDeletionQueue(logger, localData, reporter);
        var archiveService = new TicketArchiveService(logger, localData);
        var crawler = new TicketCrawler(logger, localData, new TicketResourceDownloader(logger));
        var workflow = new TicketWorkflowService(logger, ticketManager, crawler, archiveService, deletions, reporter);
        var cardService = new TicketCardService(logger, ticketManager, new TicketSuggestionService(logger, configLoader, new DisabledAiClient(), reporter), reporter);
        var soothe = new TicketSootheService(logger, ticketManager);

        using var service = new TicketMaintenanceService(
            logger,
            client,
            configLoader,
            ticketManager,
            workflow,
            cardService,
            deletions,
            soothe,
            reporter,
            clock,
            deletionScanInterval: TimeSpan.FromMilliseconds(40),
            maintenanceInterval: TimeSpan.FromMinutes(5));

        // 1. 注册周期任务声明
        service.RegisterHealthJobs();
        var registered = Assert.Single(reporter.RegisteredJobs);
        Assert.Equal(TicketMaintenanceService.MaintenanceJobId, registered.JobId);
        Assert.Equal(120, registered.GracePeriodSeconds);

        // 2. 启动对账 Job（无 NextExpectedStartAt）
        await service.RunReconcileWithHealthAsync(CancellationToken.None);
        Assert.Contains(reporter.JobRuns, r => r.JobId == TicketMaintenanceService.ReconcileJobId && r.NextExpectedStartAt is null && !r.IsFailed);

        // 3. 空删除队列不触发 ticket-channel-delete Job
        await service.ProcessDeletionsWithHealthAsync(CancellationToken.None);
        Assert.DoesNotContain(reporter.JobRuns, r => r.JobId == TicketMaintenanceService.ChannelDeleteJobId);

        // 4. 存在到期删除项时触发 1 次按需 ticket-channel-delete Job，并落盘移除（Bot 不在服务器内 -> 跳过）
        deletions.Enqueue(guildId: 999UL, channelId: 888UL, ticketId: 1, deleteAt: clock.GetUtcNow().AddSeconds(-1));
        await deletions.SaveAsync();
        await service.ProcessDeletionsWithHealthAsync(CancellationToken.None);
        var deleteRun = Assert.Single(reporter.JobRuns, r => r.JobId == TicketMaintenanceService.ChannelDeleteJobId);
        Assert.Null(deleteRun.NextExpectedStartAt);
        Assert.Contains("跳过 1", deleteRun.Summary);
        Assert.Empty(deletions.GetDue(clock.GetUtcNow()));

        // 5. 维护巡检 Job 设置 NextExpectedStartAt
        var nextAt = clock.GetUtcNow().AddMinutes(5);
        await service.RunMaintenanceCycleWithHealthAsync(CancellationToken.None, nextAt);
        var maintRun = Assert.Single(reporter.JobRuns, r => r.JobId == TicketMaintenanceService.MaintenanceJobId);
        Assert.Equal(nextAt, maintRun.NextExpectedStartAt);
        Assert.False(maintRun.IsFailed);

        // 6. 完整 StartAsync / StopAsync：空闲高频 tick 不产生任何 ticket-channel-delete 噪音
        var deleteCountBefore = reporter.JobRuns.Count(r => r.JobId == TicketMaintenanceService.ChannelDeleteJobId);
        await service.StartAsync(CancellationToken.None);
        await Task.Delay(180);
        await service.StopAsync(CancellationToken.None);
        Assert.Equal(deleteCountBefore, reporter.JobRuns.Count(r => r.JobId == TicketMaintenanceService.ChannelDeleteJobId));
    }

    [Fact]
    public async Task TicketCoreContainer_ResolvesWithoutCycles_LoadsInteractionModules_AndDisposesCleanly()
    {
        using var dir = new TempDirectory();
        var logger = TestLoggers.Create("TicketDiWiring");
        var services = new ServiceCollection()
            .AddSingleton(CreateConfigLoader(dir))
            .AddDiscordSocketClient();

        await using var provider = TicketBotService
            .RegisterTicketCoreServices(services, logger, storageDirectory: dir.Path)
            .BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IDiscordNotificationSender>());
        Assert.NotNull(provider.GetRequiredService<IOpsAlertNotifier>());
        Assert.NotNull(provider.GetRequiredService<HealthMonitor>());
        Assert.NotNull(provider.GetRequiredService<ITicketHealthReporter>());
        Assert.NotNull(provider.GetRequiredService<TicketLocalData>());
        Assert.NotNull(provider.GetRequiredService<TicketCooldownStore>());
        Assert.NotNull(provider.GetRequiredService<TicketManager>());
        Assert.NotNull(provider.GetRequiredService<TicketSuggestionService>());
        Assert.NotNull(provider.GetRequiredService<TicketCardService>());
        Assert.NotNull(provider.GetRequiredService<TicketDeletionQueue>());
        Assert.NotNull(provider.GetRequiredService<TicketWorkflowService>());
        Assert.NotNull(provider.GetRequiredService<TicketMaintenanceService>());

        var interactions = provider.GetRequiredService<InteractionService>();
        var modules = await interactions.AddModulesAsync(typeof(TicketBotService).Assembly, provider);
        Assert.NotEmpty(modules);
    }

    private sealed class DisabledAiClient : Lunarium.Bot.AI.IAiClient
    {
        public bool IsAvailable => false;

        public Task<Lunarium.Bot.AI.AiCompletion> CompleteAsync(
            Lunarium.Bot.AI.AiCompletionRequest request,
            CancellationToken cancellationToken = default)
            => throw new Lunarium.Bot.AI.AiNotConfiguredException("disabled");
    }
}
