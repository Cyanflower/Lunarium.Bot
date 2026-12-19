using System.Reflection;
using System.Text.Json;
using Discord;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Jobs;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Common.Storage;
using Lunarium.Logging;
using Lunarium.Logging.Extensions;
using Lunarium.Scheduler;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class LibraryIntegrationTests
{
    private const ulong GuildId = 10001;
    private const ulong ForumId = 20001;

    [Fact]
    public async Task LogConfigurator_ContextPrefixes_RouteAuditAndRuntimeCorrectly()
    {
        var root = new LoggerBuilder().SetLoggerName($"LogProbe-{Guid.NewGuid():N}").Build();
        try
        {
            var bot = root.ForContext(LogConfigurator.RootContext);

            var auditOnlyContexts = new[]
            {
                GetContext(bot.ForContext("Audit.ModerationWorkflow")),
                GetContext(bot.ForContext("Audit.Enforcement")),
                GetContext(bot.ForContext("Audit.ModerationCaseStore")),
            };

            var sharedAuditContexts = new[]
            {
                GetContext(bot.ForContext("AppInteraction.ModerationCommands")),
                GetContext(bot.ForContext("AppInteraction.ModerationButtonModule")),
                GetContext(bot.ForContext("AppInteraction.MaintainCommands")),
            };

            var runtimeOnlyContexts = new[]
            {
                GetContext(root.ForContext("Program")),
                GetContext(bot),
                GetContext(bot.ForContext("Workflow.ModerationWorkflowService")),
                GetContext(bot.ForContext("Detection.ForumMessageCache")),
                GetContext(bot.ForContext("Detection.GhostBumpTracker")),
                GetContext(bot.ForContext("Detection.DiscordAuditLogDeleteAuditor")),
                GetContext(bot.ForContext("Triage.ModerationTriageService")),
                GetContext(bot.ForContext("Enforcement.EnforcementExecutor")),
                GetContext(bot.ForContext("Enforcement.ModerationCaseStore")),
                GetContext(bot.ForContext("Enforcement.ModerationCaseLocalData")),
                GetContext(bot.ForContext("Enforcement.ViolationLedgerService")),
                GetContext(bot.ForContext("Enforcement.DiscordEnforcementGateway")),
                GetContext(bot.ForContext("Enforcement.LocalArchiveRpcClient")),
                GetContext(bot.ForContext("Jobs.GhostBumpScanJob")),
                GetContext(bot.ForContext("Jobs.CacheMaintenanceJob")),
                GetContext(bot.ForContext("Jobs.ModerationCaseArchiveJob")),
            };

            var allAuditIncludes = LogConfigurator.AuditOnlyPrefixes
                .Concat(LogConfigurator.SharedAuditPrefixes)
                .ToList();

            foreach (var ctx in auditOnlyContexts)
            {
                Assert.False(PassesRuntime(ctx), $"{ctx} 不应进入 Runtime.log");
                Assert.True(PassesAudit(ctx, allAuditIncludes), $"{ctx} 必须进入 Audit.log");
                Assert.DoesNotContain("ModerationBot.Moderation.", ctx);
            }

            foreach (var ctx in sharedAuditContexts)
            {
                Assert.True(PassesRuntime(ctx), $"{ctx} 必须进入 Runtime.log");
                Assert.True(PassesAudit(ctx, allAuditIncludes), $"{ctx} 必须进入 Audit.log");
                Assert.DoesNotContain("ModerationBot.Moderation.", ctx);
            }

            foreach (var ctx in runtimeOnlyContexts)
            {
                Assert.True(PassesRuntime(ctx), $"{ctx} 必须进入 Runtime.log");
                Assert.False(PassesAudit(ctx, allAuditIncludes), $"{ctx} 不应进入 Audit.log");
                Assert.DoesNotContain("ModerationBot.Moderation.", ctx);
            }
        }
        finally
        {
            await DisposeLoggerAsync(root);
        }
    }

    [Fact]
    public async Task ForumMessageCache_DirtyDebouncer_AutoPersistsWithoutManualSaveCall()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var docName = $"DirtyDebounce-{Guid.NewGuid():N}";
            var now = DateTimeOffset.UtcNow;

            await using (var store = new DocumentStore<MessageWindowDocument>(
                docName, ModerationJsonContext.Relaxed.MessageWindowDocument, _ => { }, true, dir))
            await using (var cache = new ForumMessageCache(logger, store, TimeSpan.FromMilliseconds(50)))
            {
                var meta = new CachedThreadMeta
                {
                    ThreadId = 5001,
                    GuildId = GuildId,
                    ForumChannelId = ForumId,
                    ForumName = "测试区",
                    Title = "防抖落盘测试帖",
                    OwnerId = 42,
                    CreatedAt = now.AddMinutes(-5),
                    UpdatedAt = now,
                };
                var msg = MessageAnalyzer.Analyze(new RawMessageInput
                {
                    MessageId = 6001,
                    GuildId = GuildId,
                    ForumChannelId = ForumId,
                    ThreadId = 5001,
                    AuthorId = 42,
                    AuthorDisplayName = "Tester",
                    CreatedAt = now,
                    Content = "测试 DirtyDebouncer 自动落盘内容",
                }, minSubstantiveChars: 5);

                cache.RecordMessage(msg, meta, new RuleThresholds());

                // 不手动调 SaveAndFlushAsync，等待 DirtyDebouncer 自动触发落盘
                var persisted = false;
                var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    var snapshot = store.Read();
                    if (snapshot.Guilds.Any(g => g.GuildId == GuildId && g.Messages.Any(m => m.MessageId == 6001)))
                    {
                        persisted = true;
                        break;
                    }

                    await Task.Delay(25);
                }

                Assert.True(persisted, "ForumMessageCache 应通过 DirtyDebouncer 在未手动调用 SaveAndFlushAsync 时自动落盘");
            }

            // 重启重载验证磁盘快照可读
            await using var reloadedStore = new DocumentStore<MessageWindowDocument>(
                docName, ModerationJsonContext.Relaxed.MessageWindowDocument, _ => { }, true, dir);
            await using var reloadedCache = new ForumMessageCache(logger, reloadedStore, TimeSpan.FromSeconds(30));
            var reloaded = reloadedCache.GetMessage(GuildId, 6001);
            Assert.NotNull(reloaded);
            Assert.Equal("测试 DirtyDebouncer 自动落盘内容", reloaded.Content);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SchedulerJobs_RegisterInPrivateContainerAndExecuteGhostScanAndCacheMaintenance()
    {
        var dir = CreateTempDir();
        var rootLogger = CreateLogger();
        var logger = rootLogger.ForContext(LogConfigurator.RootContext);
        try
        {
            var cfgPath = Path.Combine(dir, "appsettings.json");
            var cfg = new ModerationConfig
            {
                DeployerConfig = new DeployerConfig
                {
                    DeployerIds = [1001UL],
                    PrimaryMaintainerId = 1002UL,
                    LogChannelId = 900001UL,
                },
                AiConfig = new AiConfig
                {
                    Enabled = false,
                },
                GuildConfigs = new Dictionary<ulong, GuildConfig>
                {
                    [GuildId] = new()
                    {
                        MonitorForumChannelIds = [ForumId],
                        StaffRoleIds = [30001UL],
                        ReviewChannelId = 40001UL,
                        AuditLogChannelId = 40002UL,
                        PublicityChannelId = 40003UL,
                    },
                },
            };
            File.WriteAllText(cfgPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));

            var services = new ServiceCollection()
                .AddSingleton(logger)
                .AddSingleton(new ConfigLoader<ModerationConfig>(logger, cfgPath))
                .AddSingleton(new DocumentStore<MessageWindowDocument>(
                    $"SchedMsg-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.MessageWindowDocument, _ => { }, true, dir))
                .AddSingleton(new DocumentStore<ViolationLedgerDocument>(
                    $"SchedLedger-{Guid.NewGuid():N}", ModerationJsonContext.Relaxed.ViolationLedgerDocument, _ => { }, true, dir))
                .AddSingleton(new ModerationCaseLocalData(logger, Path.Combine(dir, $"SchedCases-{Guid.NewGuid():N}")))
                .AddSingleton<ForumMessageCache>()
                .AddSingleton<RuleDetectionEngine>()
                .AddSingleton<IGhostDeleteAuditor>(new SelfDeleteAuditor())
                .AddSingleton<GhostBumpTracker>()
                .AddSingleton<ViolationLedgerService>()
                .AddSingleton<ModerationCaseStore>()
                .AddSingleton<IAiAgentRunner>(new UnavailableAgentRunner())
                .AddSingleton<IArchiveRpcClient>(new NoopArchiveRpcClient())
                .AddSingleton<IDiscordEnforcementGateway>(new NoopDiscordGateway())
                .AddSingleton<ModerationTriageService>()
                .AddSingleton<EnforcementExecutor>()
                .AddSingleton<ModerationWorkflowService>()
                .AddSingleton<GhostBumpScanJob>()
                .AddSingleton<CacheMaintenanceJob>()
                .AddSingleton<ModerationCaseArchiveJob>()
                .AddSingleton<LunariumScheduler>(provider =>
                    new LunariumScheduler(provider, logger.ToMicrosoftLogger("Scheduler")));

            await using var provider = services.BuildServiceProvider();
            var scheduler = provider.GetRequiredService<LunariumScheduler>();
            var cache = provider.GetRequiredService<ForumMessageCache>();
            var ghostJob = provider.GetRequiredService<GhostBumpScanJob>();
            var maintenanceJob = provider.GetRequiredService<CacheMaintenanceJob>();
            var archiveJob = provider.GetRequiredService<ModerationCaseArchiveJob>();

            // 1. 注册并启动 LunariumScheduler，核对定时任务信息
            var tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            scheduler
                .ScheduleInterval<GhostBumpScanJob>(intervalMinutes: 1, name: "幽灵顶帖巡检", timeZone: tz)
                .ScheduleIntervalAsync<CacheMaintenanceJob>(intervalMinutes: 10, name: "消息缓存维护", timeZone: tz)
                .ScheduleIntervalAsync<ModerationCaseArchiveJob>(intervalMinutes: 30, name: "历史单据归档", timeZone: tz);
            scheduler.Start();

            var jobsInfo = scheduler.GetAllJobsInfo();
            Assert.Contains("幽灵顶帖巡检", jobsInfo);
            Assert.Contains("消息缓存维护", jobsInfo);
            Assert.Contains("历史单据归档", jobsInfo);

            // 2. 注入一条超过 25h 的过期消息 + 两条已到期的幽灵顶帖候选，验证两个 Job 执行逻辑
            var now = DateTimeOffset.UtcNow;
            var meta = new CachedThreadMeta
            {
                ThreadId = 7701,
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ForumName = "测试区",
                Title = "巡检测试帖",
                OwnerId = 88,
                CreatedAt = now.AddHours(-30),
                UpdatedAt = now.AddHours(-26),
            };
            cache.RecordMessage(new CachedForumMessage
            {
                MessageId = 77001,
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ThreadId = 7701,
                AuthorId = 99,
                AuthorDisplayName = "OldUser",
                CreatedAt = now.AddHours(-26),
                Content = "过期的历史消息内容",
                VisibleCharCount = 9,
                IsLowInformation = false,
            }, meta, new RuleThresholds());

            cache.AddPendingGhostCheck(new PendingGhostCheck
            {
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ThreadId = 7701,
                MessageId = 77002,
                AuthorId = 88,
                AuthorDisplayName = "OpUser",
                CreatedAt = now.AddMinutes(-20),
                DeletedAt = now.AddMinutes(-19),
                Deadline = now.AddMinutes(-9),
            });
            cache.AddPendingGhostCheck(new PendingGhostCheck
            {
                GuildId = GuildId,
                ForumChannelId = ForumId,
                ThreadId = 7701,
                MessageId = 77003,
                AuthorId = 88,
                AuthorDisplayName = "OpUser",
                CreatedAt = now.AddMinutes(-15),
                DeletedAt = now.AddMinutes(-14),
                Deadline = now.AddMinutes(-4),
            });

            ghostJob.Execute();
            Assert.Equal(2, cache.GetRecentGhostBumps(GuildId, 88, now.AddHours(-24)).Count);

            await maintenanceJob.ExecuteAsync();
            Assert.Null(cache.GetMessage(GuildId, 77001));

            // 3. 模拟 ModerationBotService.StopAsync：先 Stop + DisposeAsync，再随容器 DisposeAsync，确认幂等不抛异常
            scheduler.Stop();
            await scheduler.DisposeAsync();
        }
        finally
        {
            await DisposeLoggerAsync(rootLogger);
            TryDeleteDir(dir);
        }
    }

    private static string GetContext(ILogger logger) =>
        (string)logger.GetType()
            .GetMethod("GetContext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(logger, null)!;

    private static bool PassesRuntime(string ctx) =>
        !LogConfigurator.AuditOnlyPrefixes.Any(p => ctx.StartsWith(p, StringComparison.Ordinal));

    private static bool PassesAudit(string ctx, IEnumerable<string> includes) =>
        includes.Any(p => ctx.StartsWith(p, StringComparison.Ordinal));

    private static ILogger CreateLogger() =>
        new LoggerBuilder().SetLoggerName($"LibIntTest-{Guid.NewGuid():N}").Build();

    private static async Task DisposeLoggerAsync(ILogger logger)
    {
        if (logger is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-mod-libint-{Guid.NewGuid():N}");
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

    private sealed class SelfDeleteAuditor : IGhostDeleteAuditor
    {
        public Task<DeleteActorKind> ResolveDeleteActorAsync(
            ulong guildId, ulong threadId, ulong authorId, DateTimeOffset deletedAt, CancellationToken cancellationToken) =>
            Task.FromResult(DeleteActorKind.Self);
    }

    private sealed class UnavailableAgentRunner : IAiAgentRunner
    {
        public bool IsAvailable => false;

        public Task<AiAgentResult<T>> RunAsync<T>(
            AiAgentRequest request,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> outputTypeInfo,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Should not be called");
    }

    private sealed class NoopArchiveRpcClient : IArchiveRpcClient
    {
        public Task<Framework.LocalHttp.RpcCallResult<Proto.Archive.PriorityArchiveAddResponse>> AddPriorityArchiveAsync(
            Proto.Archive.PriorityArchiveAddRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<Framework.LocalHttp.RpcCallResult<Proto.Archive.SimpleArchiveResponse>> RemovePriorityArchiveAsync(
            Proto.Archive.PriorityArchiveRemoveRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<Framework.LocalHttp.RpcCallResult<Proto.Archive.ThreadLockResponse>> LockThreadAsync(
            Proto.Archive.ThreadLockRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<Framework.LocalHttp.RpcCallResult<Proto.Archive.ThreadUnlockResponse>> UnlockThreadAsync(
            Proto.Archive.ThreadUnlockRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class NoopDiscordGateway : IDiscordEnforcementGateway
    {
        public Task<(bool Sent, string? Error)> SendDmReminderAsync(DmReminderPayload payload, CancellationToken cancellationToken) =>
            Task.FromResult((true, (string?)null));

        public Task<(bool Success, string? Error)> ApplyTimeoutAsync(ulong guildId, ulong userId, TimeSpan duration, string auditReason, CancellationToken cancellationToken) =>
            Task.FromResult((true, (string?)null));

        public Task<(bool Success, string? Error)> RemoveTimeoutAsync(ulong guildId, ulong userId, string auditReason, CancellationToken cancellationToken) =>
            Task.FromResult((true, (string?)null));

        public Task<(ulong MessageId, string? Error)> SendPublicityAsync(ulong channelId, PublicityPayload payload, CancellationToken cancellationToken) =>
            Task.FromResult((1UL, (string?)null));

        public Task<(ulong MessageId, string? Error)> SendCardAsync(ulong channelId, MessageComponent card, CancellationToken cancellationToken) =>
            Task.FromResult((1UL, (string?)null));

        public Task<bool> EditCardAsync(ulong channelId, ulong messageId, MessageComponent card, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<ulong> FetchThreadOwnerIdAsync(ulong threadId, CancellationToken cancellationToken) =>
            Task.FromResult(0UL);
    }
}
