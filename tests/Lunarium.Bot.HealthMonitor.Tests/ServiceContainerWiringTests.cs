using Discord.Interactions;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.HealthMonitor.Alerting;
using Lunarium.Bot.HealthMonitor.Dashboard;
using Lunarium.Bot.HealthMonitor.HostMetrics;
using Lunarium.Bot.HealthMonitor.Ingress;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Probing;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;
using Lunarium.Common.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class ServiceContainerWiringTests
{
    [Fact]
    public async Task MonitorCoreContainer_ResolvesWithoutCyclesAndDisposesCleanly()
    {
        using var dir = new TempDirectory();
        var configPath = Path.Combine(dir.Path, "appsettings.json");
        File.WriteAllText(configPath, """
            {
              "DeployerConfig": {
                "DeployerIds": [100000000000000001],
                "PrimaryMaintainerId": 100000000000000001,
                "LogChannelId": 0,
                "AllowModifyByInteraction": false
              },
              "HealthConfig": { "Enabled": false, "Host": "127.0.0.1", "Port": 52000 },
              "RpcConfig": { "Local": { "Enabled": false, "Host": "127.0.0.1", "Port": 52000 }, "Remote": {} },
              "MonitorOptions": {},
              "GuildConfigs": {
                "100000000000000002": {
                  "DashboardChannelId": 100000000000000003,
                  "AlertChannelId": 100000000000000004,
                  "MentionMaintainerOnCritical": true,
                  "DirectMessageMaintainerOnCritical": false
                }
              }
            }
            """);

        var logger = TestLoggers.Create("Wiring");
        var services = new ServiceCollection()
            .AddSingleton(new ConfigLoader<HealthMonitorConfig>(logger, configPath))
            .AddDiscordSocketClient()
            .AddInteractionService()
            .AddSingleton(new DocumentStore<MonitorRegistryDocument>(
                documentName: $"WiringRegistry-{Guid.NewGuid():N}",
                typeInfo: HealthMonitorJson.Context.MonitorRegistryDocument,
                storageDirectory: dir.Path,
                logError: _ => { },
                allowCorruptRebuild: true));

        await using var provider = HealthMonitorBotService
            .RegisterMonitorCoreServices(services, logger)
            .BuildServiceProvider();

        var dirtyQueue = provider.GetRequiredService<DashboardDirtyQueue>();
        Assert.Same(dirtyQueue, provider.GetRequiredService<IDashboardNotifier>());
        var alertNotifier = provider.GetRequiredService<AlertNotifier>();
        Assert.Same(alertNotifier, provider.GetRequiredService<IAlertSink>());
        var probe = provider.GetRequiredService<SystemdProbe>();
        Assert.Same(probe, provider.GetRequiredService<IBotOfflineDiagnosticProbe>());
        Assert.NotNull(provider.GetRequiredService<HostMetricsService>());
        Assert.NotNull(provider.GetRequiredService<BotRegistryService>());
        Assert.NotNull(provider.GetRequiredService<HealthEvaluator>());
        Assert.NotNull(provider.GetRequiredService<DashboardRenderer>());
        Assert.NotNull(provider.GetRequiredService<HealthIngressServer>());

        var interactions = provider.GetRequiredService<InteractionService>();
        var modules = await interactions.AddModulesAsync(typeof(HealthMonitorBotService).Assembly, provider);
        Assert.Equal(2, modules.Count());
    }
}
