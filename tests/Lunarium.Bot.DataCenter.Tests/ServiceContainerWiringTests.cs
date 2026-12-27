using System.Text.Json;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.Database;
using Lunarium.Bot.DataCenter.DataFetcher;
using Lunarium.Bot.DataCenter.DataProcess;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Rpc;
using Lunarium.Bot.DataCenter.Scheduler;
using Lunarium.Bot.DataCenter.UrlSignedInfoCache;
using Lunarium.Bot.DataCenter.Utils;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.DataCenter.Tests;

public sealed class ServiceContainerWiringTests
{
    [Fact]
    public async Task RegisterDataCenterCoreServices_ResolvesAllFrameworkAndBusinessSingletons()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dc-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var logger = new LoggerBuilder().SetLoggerName($"DataCenterDI-{Guid.NewGuid():N}").Build();
        ServiceProvider? sp = null;

        try
        {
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

            var configLoader = new DataCenterConfigLoader(logger, cfgPath);
            var services = new ServiceCollection()
                .AddDiscordSocketClient(proxyUrl: null, c =>
                {
                    c.GatewayIntents = GatewayIntents.AllUnprivileged | GatewayIntents.GuildMembers | GatewayIntents.MessageContent;
                    c.DefaultRetryMode = RetryMode.AlwaysFail;
                })
                .AddSingleton(configLoader)
                .AddSingleton<ConfigLoader<DataCenterConfig>>(configLoader);

            sp = DataCenterBotService.RegisterDataCenterCoreServices(services, logger).BuildServiceProvider();

            // Framework 标准件
            Assert.Same(sp.GetRequiredService<DataCenterConfigLoader>(), sp.GetRequiredService<ConfigLoader<DataCenterConfig>>());
            Assert.NotNull(sp.GetRequiredService<DiscordSocketClient>());
            Assert.NotNull(sp.GetRequiredService<InteractionService>());
            Assert.NotNull(sp.GetRequiredService<DiscordLogAdapter>());
            Assert.NotNull(sp.GetRequiredService<Notifier>());
            Assert.NotNull(sp.GetRequiredService<CommandSynchronizer>());
            Assert.NotNull(sp.GetRequiredService<HealthMonitor>());
            Assert.NotNull(sp.GetRequiredService<IDataCenterHealthReporter>());
            Assert.NotNull(sp.GetRequiredService<Lunarium.Bot.Framework.RateLimiting.RateLimitedExecutor>());

            // 核心业务单例
            Assert.NotNull(sp.GetRequiredService<DatabaseService>());
            Assert.NotNull(sp.GetRequiredService<DataProcessService>());
            Assert.NotNull(sp.GetRequiredService<UrlSignedInfoCacheService>());
            Assert.NotNull(sp.GetRequiredService<ThreadActivityTracker>());
            Assert.NotNull(sp.GetRequiredService<ThreadScanner>());
            Assert.NotNull(sp.GetRequiredService<MembersScanner>());
            Assert.NotNull(sp.GetRequiredService<Listener>());
            Assert.NotNull(sp.GetRequiredService<DataAnalysis>());

            // 内部 HTTP RPC
            Assert.Same(
                sp.GetRequiredService<PendingWorkUpdateMessageTracker>(),
                sp.GetRequiredService<PendingWorkUpdateMessageTracker>());
            Assert.NotNull(sp.GetRequiredService<IWorkUpdateService>());
            Assert.NotNull(sp.GetRequiredService<DataCenterRpcServer>());

            // 7 个定时任务与调度器
            Assert.NotNull(sp.GetRequiredService<AnalysisAsyncJob>());
            Assert.NotNull(sp.GetRequiredService<FullSyncAsyncJob>());
            Assert.NotNull(sp.GetRequiredService<FullDeepSyncAsyncJob>());
            Assert.NotNull(sp.GetRequiredService<ActiveThreadPollJob>());
            Assert.NotNull(sp.GetRequiredService<SyncMembersAndRolesJob>());
            Assert.NotNull(sp.GetRequiredService<UrlSignedInfoCacheSyncAsyncJob>());
            Assert.NotNull(sp.GetRequiredService<UrlSignedInfoCacheCheckAsyncJob>());
            Assert.NotNull(sp.GetRequiredService<LunariumScheduler>());
        }
        finally
        {
            if (sp is not null)
            {
                await sp.DisposeAsync();
            }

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
}
