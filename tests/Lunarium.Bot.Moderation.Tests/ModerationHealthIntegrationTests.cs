using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.AI;
using Lunarium.Bot.AI.Interaction;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Jobs;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Bot.Proto.Archive;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Storage;
using Lunarium.Logging;
using Lunarium.Logging.Extensions;
using Lunarium.Scheduler;

using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class ModerationHealthIntegrationTests
{
    private const string AuthToken = "moderation-health-test-token";
    private const ulong GuildId = 100000000000000003UL;
    private const ulong ForumId = 100000000000000010UL;
    private const ulong ThreadId = 100000000000000020UL;
    private const ulong MsgId = 100000000000000030UL;
    private const ulong ReviewChannelId = 100000000000000031UL;
    private const ulong AuditLogChannelId = 100000000000000032UL;
    private const ulong PublicityChannelId = 100000000000000033UL;
    private const ulong UserId = 100000000000000040UL;
    private const ulong ActorId = 100000000000000050UL;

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
                        AllocRunId = $"mod-run-{Interlocked.Increment(ref _runSeq)}",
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

    private sealed class RecordingModerationHealthReporter : IModerationHealthReporter
    {
        public record IncidentCall(string Category, IncidentSeverity Severity, string Title, string? Detail, string? DedupeKey, bool Resolved);
        public record JobRunCall(string JobId, string? Summary, bool IsFailed, string? FailureMessage, bool IsImportant, DateTimeOffset? NextExpectedStartAt);

        public ConcurrentQueue<IncidentCall> Incidents { get; } = new();
        public ConcurrentQueue<JobRunCall> JobRuns { get; } = new();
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
            JobRuns.Enqueue(new JobRunCall(jobId, ctx.Summary, ctx.IsFailed, ctx.FailureMessage, ctx.IsImportant, ctx.NextExpectedStartAt));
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
                _activeKeys[$"{category.Trim()}:{dedupeKey.Trim()}"] = 1;
            }

            Incidents.Enqueue(new IncidentCall(category, severity, title, detail, dedupeKey, Resolved: false));
        }

        public void ResolveIncidentIfActive(
            string category,
            string dedupeKey,
            string title,
            string? detail = null)
        {
            if (!_activeKeys.TryRemove($"{category.Trim()}:{dedupeKey.Trim()}", out _))
            {
                return;
            }

            Incidents.Enqueue(new IncidentCall(category, IncidentSeverity.Info, title, detail, dedupeKey, Resolved: true));
        }
    }

    private sealed class StubAiClient(Func<AiCompletionRequest, CancellationToken, Task<AiCompletion>> handler) : IAiClient
    {
        public bool IsAvailable => true;

        public Task<AiCompletion> CompleteAsync(AiCompletionRequest request, CancellationToken cancellationToken = default)
            => handler(request, cancellationToken);
    }

    private sealed class StubAgentRunner(Func<AiAgentRequest, CancellationToken, Task<string>> handler) : IAiAgentRunner
    {
        public bool IsAvailable => true;

        public async Task<AiAgentResult<T>> RunAsync<T>(
            AiAgentRequest request,
            JsonTypeInfo<T> outputTypeInfo,
            CancellationToken cancellationToken = default)
        {
            var raw = await handler(request, cancellationToken);
            var output = JsonSerializer.Deserialize(raw, outputTypeInfo)!;
            return new AiAgentResult<T>
            {
                Output = output,
                RawText = raw,
                TotalUsage = new AiUsage { InputTokens = 10, OutputTokens = 5 },
                TurnsUsed = 1,
                Traces = [],
                Model = "deepseek-flash",
                Duration = TimeSpan.FromMilliseconds(10),
            };
        }
    }

    private sealed class StubArchiveRpcClient : IArchiveRpcClient
    {
        public Func<PriorityArchiveAddRequest, RpcCallResult<PriorityArchiveAddResponse>> OnAdd { get; set; } =
            _ => new RpcCallResult<PriorityArchiveAddResponse>(true, HttpStatusCode.OK, new PriorityArchiveAddResponse());

        public Task<RpcCallResult<PriorityArchiveAddResponse>> AddPriorityArchiveAsync(
            PriorityArchiveAddRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(OnAdd(request));

        public Task<RpcCallResult<SimpleArchiveResponse>> RemovePriorityArchiveAsync(
            PriorityArchiveRemoveRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<RpcCallResult<ThreadLockResponse>> LockThreadAsync(
            ThreadLockRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<RpcCallResult<ThreadUnlockResponse>> UnlockThreadAsync(
            ThreadUnlockRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    private sealed class StubDiscordGateway : IDiscordEnforcementGateway
    {
        public ulong NextCardId { get; set; } = 9001UL;
        public string? CardError { get; set; }
        public ulong NextPublicityId { get; set; } = 9002UL;
        public string? PublicityError { get; set; }

        public Task<(bool Sent, string? Error)> SendDmReminderAsync(DmReminderPayload payload, CancellationToken cancellationToken)
            => Task.FromResult((true, (string?)null));

        public Task<(bool Success, string? Error)> ApplyTimeoutAsync(ulong guildId, ulong userId, TimeSpan duration, string auditReason, CancellationToken cancellationToken)
            => Task.FromResult((true, (string?)null));

        public Task<(bool Success, string? Error)> RemoveTimeoutAsync(ulong guildId, ulong userId, string auditReason, CancellationToken cancellationToken)
            => Task.FromResult((true, (string?)null));

        public Task<(ulong MessageId, string? Error)> SendPublicityAsync(ulong channelId, PublicityPayload payload, CancellationToken cancellationToken)
            => Task.FromResult((NextPublicityId, PublicityError));

        public Task<(ulong MessageId, string? Error)> SendCardAsync(ulong channelId, MessageComponent card, CancellationToken cancellationToken)
            => Task.FromResult((NextCardId, CardError));

        public Task<bool> EditCardAsync(ulong channelId, ulong messageId, MessageComponent card, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<ulong> FetchThreadOwnerIdAsync(ulong threadId, CancellationToken cancellationToken)
            => Task.FromResult(UserId);
    }

    private sealed class NoopDeleteAuditor : IMessageDeleteAuditor
    {
        public Task<DeleteActorKind> ResolveDeleteActorAsync(
            ulong guildId, ulong threadId, ulong authorId, DateTimeOffset deletedAt, CancellationToken cancellationToken)
            => Task.FromResult(DeleteActorKind.Unknown);
    }

    [Fact]
    public async Task ModerationCoreContainer_ResolvesWithoutCycles_LoadsInteractionModules_AndDisposesCleanly()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger("ModDiWiring");
        try
        {
            var cfgLoader = CreateConfigLoader(dir, aiEnabled: false);
            var services = new ServiceCollection()
                .AddSingleton(cfgLoader)
                .AddDiscordSocketClient(null);

            await using var provider = ModerationBotService
                .RegisterModerationCoreServices(services, logger, storageDirectory: dir)
                .BuildServiceProvider();

            Assert.NotNull(provider.GetRequiredService<IDiscordNotificationSender>());
            Assert.NotNull(provider.GetRequiredService<IOpsAlertNotifier>());
            Assert.NotNull(provider.GetRequiredService<HealthMonitor>());
            Assert.NotNull(provider.GetRequiredService<IModerationHealthReporter>());
            Assert.NotNull(provider.GetRequiredService<RateLimitedExecutor>());
            Assert.NotNull(provider.GetRequiredService<ForumMessageCache>());
            Assert.NotNull(provider.GetRequiredService<ViolationLedgerService>());
            Assert.NotNull(provider.GetRequiredService<ScriptPenaltyService>());
            Assert.NotNull(provider.GetRequiredService<ModerationCaseLocalData>());
            Assert.NotNull(provider.GetRequiredService<ModerationCaseStore>());
            Assert.NotNull(provider.GetRequiredService<DiscordEnforcementGateway>());
            Assert.NotNull(provider.GetRequiredService<IDiscordEnforcementGateway>());
            Assert.NotNull(provider.GetRequiredService<ModerationTriageService>());
            Assert.NotNull(provider.GetRequiredService<EnforcementExecutor>());
            Assert.NotNull(provider.GetRequiredService<ModerationWorkflowService>());
            Assert.NotNull(provider.GetRequiredService<CacheMaintenanceJob>());
            Assert.NotNull(provider.GetRequiredService<ModerationCaseArchiveJob>());
            Assert.NotNull(provider.GetRequiredService<LunariumScheduler>());

            var interactions = provider.GetRequiredService<InteractionService>();
            var modules = await interactions.AddModulesAsync(typeof(ModerationBotService).Assembly, provider);
            Assert.NotEmpty(modules);
            var aiModule = await interactions.AddLunariumAiInteractionModulesAsync(provider);
            Assert.NotNull(aiModule);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ModerationHealthReporter_EndToEndLoopback_WithRealScheduler_CoversRegisterJobsAndGracefulShutdown()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger("ModLoopback");
        try
        {
            var tokenPath = Path.Combine(dir, "health.token");
            File.WriteAllText(tokenPath, AuthToken);

            await using var server = new FakeMonitorServer(logger);
            using var discordClient = new DiscordSocketClient();
            await using var healthMonitor = new HealthMonitor(
                discordClient,
                logger,
                new HealthConfig
                {
                    Enabled = true,
                    Host = "127.0.0.1",
                    Port = server.Port,
                    AuthTokenFile = tokenPath,
                    BotId = "Lunarium.Bot.Moderation.Test",
                });

            var reporter = new ModerationHealthReporter(healthMonitor);
            var configLoader = CreateConfigLoader(dir, aiEnabled: false);
            await using var msgStore = new DocumentStore<MessageWindowDocument>(
                $"LoopMsg-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.MessageWindowDocument, _ => { }, true, dir);
            await using var ledgerStore = new DocumentStore<ViolationLedgerDocument>(
                $"LoopLedger-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.ViolationLedgerDocument, _ => { }, true, dir);
            await using var cache = new ForumMessageCache(logger, msgStore, TimeSpan.FromMinutes(10), pruneOnLoad: true, reporter);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore, reporter);
            var localData = new ModerationCaseLocalData(logger, Path.Combine(dir, "cases"), reporter);
            await using var caseStore = new ModerationCaseStore(logger, localData, reporter);
            var ruleEngine = new RuleDetectionEngine(cache);
            var deleteTracker = new MessageDeleteTracker(logger, cache, ruleEngine, new NoopDeleteAuditor());
            var triage = new ModerationTriageService(logger, configLoader, new StubAgentRunner((_, _) => throw new InvalidOperationException()), cache, ledger, aiClient: null, scriptPenalties: null, reporter);
            var executor = new EnforcementExecutor(logger, caseStore, ledger, new StubArchiveRpcClient(), new StubDiscordGateway(), scriptPenalties: null, reporter);
            await using var workflow = new ModerationWorkflowService(logger, configLoader, cache, ruleEngine, deleteTracker, triage, ledger, caseStore, executor, new StubDiscordGateway(), scriptPenalties: null, reporter);

            LunariumScheduler? scheduler = null;
            var services = new ServiceCollection()
                .AddSingleton(sp => new CacheMaintenanceJob(logger, workflow, scheduler, reporter))
                .AddSingleton(sp => new ModerationCaseArchiveJob(logger, caseStore, scheduler, reporter));
            await using var jobSp = services.BuildServiceProvider();
            scheduler = new LunariumScheduler(jobSp, logger.ToMicrosoftLogger("Scheduler"));
            await using var _ = scheduler;

            var tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            scheduler
                .ScheduleIntervalAsync<CacheMaintenanceJob>(intervalMinutes: 10, name: CacheMaintenanceJob.JobName, timeZone: tz)
                .ScheduleIntervalAsync<ModerationCaseArchiveJob>(intervalMinutes: 30, name: ModerationCaseArchiveJob.JobName, timeZone: tz);
            scheduler.Start();

            try
            {
                await WaitUntilAsync(
                    () =>
                    {
                        var jobs = scheduler.GetJobs();
                        return jobs.Count == 2 && jobs.All(j => j.NextRun is not null);
                    },
                    TimeSpan.FromSeconds(5));

                reporter.RegisterScheduledJobs(scheduler, TimeSpan.FromMinutes(3));
                healthMonitor.StartReporting();

                await WaitUntilAsync(() => server.Registers.Count >= 1 && server.Heartbeats.Count >= 1, TimeSpan.FromSeconds(5));
                Assert.True(server.Registers.TryDequeue(out var reg));
                Assert.Equal("Lunarium.Bot.Moderation.Test", reg.BotId);
                Assert.NotNull(reg.InitialJobs);
                Assert.Equal(2, reg.InitialJobs!.Count);

                var now = DateTimeOffset.UtcNow;
                var cacheSpec = Assert.Single(reg.InitialJobs, j => j.JobId == CacheMaintenanceJob.JobName);
                var archiveSpec = Assert.Single(reg.InitialJobs, j => j.JobId == ModerationCaseArchiveJob.JobName);
                Assert.Equal(180, cacheSpec.GracePeriodSeconds);
                Assert.Equal(180, archiveSpec.GracePeriodSeconds);
                Assert.NotNull(cacheSpec.NextExpectedStartAt);
                Assert.NotNull(archiveSpec.NextExpectedStartAt);
                Assert.True(cacheSpec.NextExpectedStartAt > now);
                Assert.True(archiveSpec.NextExpectedStartAt > now);

                // 执行两个已接线的 Job，验证开始/结束上报与未来 NextExpectedStartAt
                var cacheJob = new CacheMaintenanceJob(logger, workflow, scheduler, reporter);
                var archiveJob = new ModerationCaseArchiveJob(logger, caseStore, scheduler, reporter);
                await cacheJob.ExecuteAsync();
                await archiveJob.ExecuteAsync();

                await WaitUntilAsync(() => server.JobStarts.Count >= 2 && server.JobFinishes.Count >= 2, TimeSpan.FromSeconds(5));
                var finishes = server.JobFinishes.ToArray();

                var cacheFinish = Assert.Single(finishes, f => f.JobId == CacheMaintenanceJob.JobName);
                Assert.True(cacheFinish.Success);
                Assert.Contains("清理消息", cacheFinish.FormatInfo);
                Assert.True(cacheFinish.NextExpectedStartAt > now);

                var archiveFinish = Assert.Single(finishes, f => f.JobId == ModerationCaseArchiveJob.JobName);
                Assert.True(archiveFinish.Success);
                Assert.Contains("归档 0 单", archiveFinish.FormatInfo);
                Assert.True(archiveFinish.NextExpectedStartAt > now);

                await healthMonitor.StopReportingAsync("GracefulShutdown");
                Assert.True(server.Shutdowns.TryDequeue(out var shutdown));
                Assert.Equal("GracefulShutdown", shutdown.Reason);
            }
            finally
            {
                scheduler.Stop();
            }
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ModerationCaseArchiveJob_PartialFailure_ReportsWarningAndResolvesOnRecovery()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger("ModArchiveFail");
        var reporter = new RecordingModerationHealthReporter();
        try
        {
            var localData = new ModerationCaseLocalData(logger, Path.Combine(dir, "cases"), reporter);
            var oldTime = DateTimeOffset.UtcNow.AddDays(-10);

            await using (var caseStore = new ModerationCaseStore(logger, localData, reporter))
            {
                var created = await caseStore.CreateCaseAsync(id => new ModerationCase
                {
                    CaseId = id,
                    GuildId = GuildId,
                    TargetUserId = UserId,
                    TargetDisplayName = "User",
                    Source = ModerationCaseSource.AutoDetected,
                    Status = ModerationCaseStatus.Executed,
                    CreatedAt = oldTime,
                    LastUpdatedAt = oldTime,
                    TriggeredRules = [ModerationRuleKind.OpOldThreadCooldown],
                    TriggerSummary = "test",
                });
                // Overwrite file directly before reloading store so LastUpdatedAt stays old and eligible for archive.
                created.LastUpdatedAt = oldTime;
                localData.Save(created);
            }

            await using var reloadedStore = new ModerationCaseStore(logger, localData, reporter);
            Directory.CreateDirectory(localData.ArchiveRoot);
            var collisionPath = Path.Combine(localData.ArchiveRoot, "mod-00001.json");
            File.WriteAllText(collisionPath, "{}");

            var job = new ModerationCaseArchiveJob(logger, reloadedStore, scheduler: null, reporter);
            await job.ExecuteAsync();

            var failedRun = Assert.Single(reporter.JobRuns);
            Assert.True(failedRun.IsFailed);
            Assert.False(failedRun.IsImportant);
            Assert.Contains("失败 1 单", failedRun.Summary);

            var warnIncident = Assert.Single(reporter.Incidents);
            Assert.Equal("Storage", warnIncident.Category);
            Assert.Equal(IncidentSeverity.Warning, warnIncident.Severity);
            Assert.Equal("case-archive-io", warnIncident.DedupeKey);
            Assert.False(warnIncident.Resolved);

            File.Delete(collisionPath);
            await job.ExecuteAsync();

            var calls = reporter.Incidents.ToArray();
            Assert.Equal(2, calls.Length);
            Assert.True(calls[1].Resolved);
            Assert.Equal("case-archive-io", calls[1].DedupeKey);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ModerationTriageService_ClassifiesAiIncidents_AndAutoResolves_ForMagiAndSingle()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger("ModAiIncidents");
        var reporter = new RecordingModerationHealthReporter();
        try
        {
            var configLoader = CreateConfigLoader(dir, aiEnabled: true, triageMode: TriageMode.MagiCouncil);
            await using var msgStore = new DocumentStore<MessageWindowDocument>(
                $"AiMsg-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.MessageWindowDocument, _ => { }, true, dir);
            await using var ledgerStore = new DocumentStore<ViolationLedgerDocument>(
                $"AiLedger-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.ViolationLedgerDocument, _ => { }, true, dir);
            await using var cache = new ForumMessageCache(logger, msgStore);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);
            var trigger = SeedTrigger(cache);

            // 1. MAGI: AiAuthenticationException -> Error (ai-auth)
            var magiAuth = new ModerationTriageService(
                logger, configLoader, new StubAgentRunner((_, _) => throw new InvalidOperationException()), cache, ledger,
                new StubAiClient((_, _) => throw new AiAuthenticationException("invalid key", "401")),
                scriptPenalties: null, reporter);
            await magiAuth.EvaluateAsync(trigger, 7, CancellationToken.None);

            // 2. MAGI: AiInsufficientBalanceException -> Error (ai-balance)
            var magiBalance = new ModerationTriageService(
                logger, configLoader, new StubAgentRunner((_, _) => throw new InvalidOperationException()), cache, ledger,
                new StubAiClient((_, _) => throw new AiInsufficientBalanceException("no balance", "402")),
                scriptPenalties: null, reporter);
            await magiBalance.EvaluateAsync(trigger, 7, CancellationToken.None);

            // 3. MAGI: AiResponseFormatException -> Warning (ai-transient)
            var magiFormat = new ModerationTriageService(
                logger, configLoader, new StubAgentRunner((_, _) => throw new InvalidOperationException()), cache, ledger,
                new StubAiClient((_, _) => throw new AiResponseFormatException("bad json", "{oops")),
                scriptPenalties: null, reporter);
            await magiFormat.EvaluateAsync(trigger, 7, CancellationToken.None);

            // 4. MAGI: AiNotConfiguredException -> no incident
            var magiNoKey = new ModerationTriageService(
                logger, configLoader, new StubAgentRunner((_, _) => throw new InvalidOperationException()), cache, ledger,
                new StubAiClient((_, _) => throw new AiNotConfiguredException("missing key")),
                scriptPenalties: null, reporter);
            await magiNoKey.EvaluateAsync(trigger, 7, CancellationToken.None);

            var incidents = reporter.Incidents.ToArray();
            Assert.Equal(3, incidents.Length);
            Assert.Contains(incidents, i => i is { Category: "AI", Severity: IncidentSeverity.Error, DedupeKey: "ai-auth", Resolved: false });
            Assert.Contains(incidents, i => i is { Category: "AI", Severity: IncidentSeverity.Error, DedupeKey: "ai-balance", Resolved: false });
            Assert.Contains(incidents, i => i is { Category: "AI", Severity: IncidentSeverity.Warning, DedupeKey: "ai-transient", Resolved: false });

            // 5. Single Agent success resolves all 3 active AI incidents
            var singleOk = new ModerationTriageService(
                logger, configLoader,
                new StubAgentRunner((_, _) => Task.FromResult("""{"decision":"Dismiss","confidence":"High","summary":"正常互动","anti_evasion_suspected":false,"script_suspected":false,"involved_thread_ids":[],"key_evidence_message_ids":[]}""")),
                cache, ledger, aiClient: null, scriptPenalties: null, reporter);
            var outcome = await singleOk.EvaluateAsync(trigger, 7, CancellationToken.None, triageModeOverride: TriageMode.Single);
            Assert.False(outcome.ShouldEscalate);

            var afterResolve = reporter.Incidents.ToArray();
            Assert.Equal(6, afterResolve.Length);
            Assert.Contains(afterResolve, i => i is { Category: "AI", DedupeKey: "ai-auth", Resolved: true });
            Assert.Contains(afterResolve, i => i is { Category: "AI", DedupeKey: "ai-balance", Resolved: true });
            Assert.Contains(afterResolve, i => i is { Category: "AI", DedupeKey: "ai-transient", Resolved: true });
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task EnforcementExecutor_ClassifiesArchiveRpcAndPublicityIncidents_AndFilters404And409()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger("ModExecIncidents");
        var reporter = new RecordingModerationHealthReporter();
        try
        {
            var localData = new ModerationCaseLocalData(logger, Path.Combine(dir, "cases"), reporter);
            await using var caseStore = new ModerationCaseStore(logger, localData, reporter);
            await using var ledgerStore = new DocumentStore<ViolationLedgerDocument>(
                $"ExecLedger-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.ViolationLedgerDocument, _ => { }, true, dir);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore, reporter);
            var rpc = new StubArchiveRpcClient();
            var gateway = new StubDiscordGateway();
            var executor = new EnforcementExecutor(logger, caseStore, ledger, rpc, gateway, scriptPenalties: null, reporter);

            async Task<ModerationCase> NewOpCaseAsync() =>
                await caseStore.CreateCaseAsync(id => new ModerationCase
                {
                    CaseId = id,
                    GuildId = GuildId,
                    TargetUserId = UserId,
                    TargetDisplayName = "User",
                    IsOpViolation = true,
                    Source = ModerationCaseSource.AutoDetected,
                    Status = ModerationCaseStatus.PendingReview,
                    CreatedAt = DateTimeOffset.UtcNow,
                    LastUpdatedAt = DateTimeOffset.UtcNow,
                    TriggeredRules = [ModerationRuleKind.OpOldThreadCooldown],
                    TriggerSummary = "test",
                    InvolvedThreadIds = [ThreadId],
                });

            CaseExecutionInput Tier4Input() => new()
            {
                Tier = 4,
                ApplyOpThreadPenalty = true,
                EffectiveReason = "违规顶帖",
                PublicityChannelId = PublicityChannelId,
            };

            // 404 / 409 should NOT report incidents
            var c404 = await NewOpCaseAsync();
            rpc.OnAdd = _ => new RpcCallResult<PriorityArchiveAddResponse>(true, HttpStatusCode.NotFound, default, "not found");
            await executor.ExecuteCaseAsync(c404.CaseId, Tier4Input(), ActorId, CancellationToken.None);

            var c409 = await NewOpCaseAsync();
            rpc.OnAdd = _ => new RpcCallResult<PriorityArchiveAddResponse>(true, HttpStatusCode.Conflict, default, "pinned");
            await executor.ExecuteCaseAsync(c409.CaseId, Tier4Input(), ActorId, CancellationToken.None);
            Assert.Empty(reporter.Incidents);

            // 401 -> Error (archive-rpc-auth)
            var c401 = await NewOpCaseAsync();
            rpc.OnAdd = _ => new RpcCallResult<PriorityArchiveAddResponse>(true, HttpStatusCode.Unauthorized, default, "bad token");
            await executor.ExecuteCaseAsync(c401.CaseId, Tier4Input(), ActorId, CancellationToken.None);

            // Connection error -> Warning (archive-rpc-unavailable)
            var cConn = await NewOpCaseAsync();
            rpc.OnAdd = _ => new RpcCallResult<PriorityArchiveAddResponse>(false, null, default, "connection refused");
            await executor.ExecuteCaseAsync(cConn.CaseId, Tier4Input(), ActorId, CancellationToken.None);

            // 200 OK + Publicity failure -> resolves both RPC incidents, reports publicity-send:{guildId}
            var cPubFail = await NewOpCaseAsync();
            rpc.OnAdd = _ => new RpcCallResult<PriorityArchiveAddResponse>(true, HttpStatusCode.OK, new PriorityArchiveAddResponse());
            gateway.NextPublicityId = 0;
            gateway.PublicityError = "channel unavailable";
            await executor.ExecuteCaseAsync(cPubFail.CaseId, Tier4Input(), ActorId, CancellationToken.None);

            // 200 OK + Publicity success -> resolves publicity-send:{guildId}
            var cOk = await NewOpCaseAsync();
            gateway.NextPublicityId = 9009UL;
            gateway.PublicityError = null;
            await executor.ExecuteCaseAsync(cOk.CaseId, Tier4Input(), ActorId, CancellationToken.None);

            var expectedPublicityKey = $"publicity-send:{GuildId}";
            var incidents = reporter.Incidents.ToArray();
            Assert.Contains(incidents, i => i is { Category: "Rpc", Severity: IncidentSeverity.Error, DedupeKey: "archive-rpc-auth", Resolved: false });
            Assert.Contains(incidents, i => i is { Category: "Rpc", Severity: IncidentSeverity.Warning, DedupeKey: "archive-rpc-unavailable", Resolved: false });
            Assert.Contains(incidents, i => i is { Category: "Rpc", DedupeKey: "archive-rpc-auth", Resolved: true });
            Assert.Contains(incidents, i => i is { Category: "Rpc", DedupeKey: "archive-rpc-unavailable", Resolved: true });
            Assert.Contains(incidents, i => i is { Category: "Discord", Severity: IncidentSeverity.Warning, Resolved: false } && i.DedupeKey == expectedPublicityKey);
            Assert.Contains(incidents, i => i is { Category: "Discord", Resolved: true } && i.DedupeKey == expectedPublicityKey);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task WorkflowReviewCardFailureAndRecovery_AndCorruptCaseFile_ReportIncidents()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger("ModWorkflowIncidents");
        var reporter = new RecordingModerationHealthReporter();
        try
        {
            var localData = new ModerationCaseLocalData(logger, Path.Combine(dir, "cases"), reporter);
            Directory.CreateDirectory(localData.ActiveRoot);
            File.WriteAllText(Path.Combine(localData.ActiveRoot, "mod-00099.json"), "{corrupt-json");
            Assert.Null(localData.Load(99));

            var corruptIncident = Assert.Single(reporter.Incidents);
            Assert.Equal("Storage", corruptIncident.Category);
            Assert.Equal(IncidentSeverity.Warning, corruptIncident.Severity);
            Assert.Equal("case-file-load", corruptIncident.DedupeKey);
            Assert.False(corruptIncident.Resolved);

            var configLoader = CreateConfigLoader(dir, aiEnabled: false);
            await using var msgStore = new DocumentStore<MessageWindowDocument>(
                $"WfMsg-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.MessageWindowDocument, _ => { }, true, dir);
            await using var ledgerStore = new DocumentStore<ViolationLedgerDocument>(
                $"WfLedger-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.ViolationLedgerDocument, _ => { }, true, dir);
            await using var cache = new ForumMessageCache(logger, msgStore);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);
            await using var caseStore = new ModerationCaseStore(logger, localData, reporter);
            var ruleEngine = new RuleDetectionEngine(cache);
            var deleteTracker = new MessageDeleteTracker(logger, cache, ruleEngine, new NoopDeleteAuditor());
            var triage = new ModerationTriageService(logger, configLoader, new StubAgentRunner((_, _) => throw new InvalidOperationException()), cache, ledger, aiClient: null, scriptPenalties: null, reporter);
            var gateway = new StubDiscordGateway { NextCardId = 0, CardError = "500 internal error" };
            var executor = new EnforcementExecutor(logger, caseStore, ledger, new StubArchiveRpcClient(), gateway, scriptPenalties: null, reporter);
            await using var workflow = new ModerationWorkflowService(logger, configLoader, cache, ruleEngine, deleteTracker, triage, ledger, caseStore, executor, gateway, scriptPenalties: null, reporter);

            var trigger1 = SeedTrigger(cache, msgOffset: 1);
            await workflow.ProcessTriggerForTestAsync(trigger1, CancellationToken.None);

            // 使用另一个用户触发新 Pending 单据并让卡片发送恢复成功
            gateway.NextCardId = 9901UL;
            gateway.CardError = null;
            var trigger2 = SeedTrigger(cache, msgOffset: 2, overrideUserId: UserId + 1);
            await workflow.ProcessTriggerForTestAsync(trigger2, CancellationToken.None);

            var expectedReviewKey = $"review-card-send:{GuildId}";
            var incidents = reporter.Incidents.ToArray();
            Assert.Contains(incidents, i => i is { Category: "Discord", Severity: IncidentSeverity.Error, Resolved: false } && i.DedupeKey == expectedReviewKey);
            Assert.Contains(incidents, i => i is { Category: "Discord", Resolved: true } && i.DedupeKey == expectedReviewKey);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    private static DetectionTrigger SeedTrigger(ForumMessageCache cache, ulong msgOffset = 0, ulong? overrideUserId = null)
    {
        var userId = overrideUserId ?? UserId;
        var msgId = MsgId + msgOffset;
        var now = DateTimeOffset.UtcNow;
        var meta = new CachedThreadMeta
        {
            ThreadId = ThreadId,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ForumName = "测试区",
            Title = "健康集成测试帖",
            OwnerId = userId,
            CreatedAt = now.AddDays(-40),
            UpdatedAt = now,
        };
        var msg = MessageAnalyzer.Analyze(new RawMessageInput
        {
            MessageId = msgId,
            GuildId = GuildId,
            ForumChannelId = ForumId,
            ThreadId = ThreadId,
            AuthorId = userId,
            AuthorDisplayName = "Tester",
            CreatedAt = now,
            Content = "顶",
        }, minSubstantiveChars: 5);
        cache.RecordMessage(msg, meta, new RuleThresholds());

        return new DetectionTrigger
        {
            GuildId = GuildId,
            UserId = userId,
            UserDisplayName = "Tester",
            IsOpViolation = true,
            MatchedRules = [ModerationRuleKind.OpOldThreadCooldown],
            InvolvedThreadIds = [ThreadId],
            EvidenceMessageIds = [msgId],
            TriggerThreadId = ThreadId,
            TriggerMessageId = msgId,
            DetectedAt = now,
            Summary = "测试触发",
        };
    }

    private static ConfigLoader<ModerationConfig> CreateConfigLoader(
        string dir,
        bool aiEnabled,
        TriageMode triageMode = TriageMode.MagiCouncil)
    {
        var cfgPath = Path.Combine(dir, "appsettings.json");
        var cfg = new ModerationConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [100000000000000001UL],
                PrimaryMaintainerId = 100000000000000001UL,
                LogChannelId = 100000000000000002UL,
            },
            HealthConfig = new HealthConfig
            {
                Enabled = false,
                Host = "127.0.0.1",
                Port = 52000,
            },
            AiConfig = new AiConfig
            {
                Enabled = aiEnabled,
                BaseUrl = "https://api.deepseek.com",
                DefaultModel = "deepseek-flash",
                ReasoningEffort = "None",
                RequestTimeoutSeconds = 30,
                MaxRetries = 1,
            },
            GuildConfigs = new Dictionary<ulong, GuildConfig>
            {
                [GuildId] = new()
                {
                    Mode = ModerationMode.Active,
                    TriageMode = triageMode,
                    MonitorForumChannelIds = [ForumId],
                    StaffRoleIds = [100000000000000099UL],
                    ReviewChannelId = ReviewChannelId,
                    AuditLogChannelId = AuditLogChannelId,
                    PublicityChannelId = PublicityChannelId,
                },
            },
        };
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        return new ConfigLoader<ModerationConfig>(CreateLogger("ModCfg"), cfgPath);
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

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static ILogger CreateLogger(string prefix) =>
        new LoggerBuilder().SetLoggerName($"{prefix}-{Guid.NewGuid():N}").Build();

    private static async Task DisposeLoggerAsync(ILogger logger)
    {
        if (logger is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-mod-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // 测试清理忽略文件锁
        }
    }
}
