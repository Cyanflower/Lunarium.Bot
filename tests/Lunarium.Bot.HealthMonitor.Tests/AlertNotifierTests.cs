using Discord;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.HealthMonitor.Alerting;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class AlertNotifierTests
{
    private sealed class FakeNotificationSender : IDiscordNotificationSender
    {
        public List<(ulong ChannelId, MessageComponent Component, AllowedMentions AllowedMentions)> ChannelAlerts { get; } = [];
        public List<(ulong UserId, MessageComponent Component)> DirectMessages { get; } = [];
        public bool ThrowOnChannelSend { get; set; }

        public Task<IUserMessage?> SendChannelComponentAsync(
            ulong channelId,
            MessageComponent component,
            AllowedMentions? allowedMentions = null,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnChannelSend)
            {
                throw new InvalidOperationException("channel down");
            }

            ChannelAlerts.Add((channelId, component, allowedMentions ?? AllowedMentions.None));
            return Task.FromResult<IUserMessage?>(null);
        }

        public Task<bool> TryEditChannelComponentAsync(
            ulong channelId,
            ulong messageId,
            MessageComponent component,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> TrySendDirectMessageAsync(
            ulong userId,
            MessageComponent component,
            AllowedMentions? allowedMentions = null,
            CancellationToken cancellationToken = default)
        {
            DirectMessages.Add((userId, component));
            return Task.FromResult(true);
        }
    }

    private static ConfigLoader<HealthMonitorConfig> CreateConfigLoader(
        TempDirectory dir,
        ulong dashboardChannelId,
        ulong alertChannelId,
        ulong maintainerId,
        bool mentionOnCritical,
        bool dmOnCritical,
        string maintainerRoleIdsJson = "null",
        string maintainerIdsJson = "null")
    {
        var deployerIdsJson = maintainerId == 0 ? "[]" : $"[{maintainerId}]";
        var path = Path.Combine(dir.Path, "appsettings.json");
        var json = $$"""
            {
              "DeployerConfig": {
                "DeployerIds": {{deployerIdsJson}},
                "PrimaryMaintainerId": {{maintainerId}},
                "LogChannelId": 0,
                "AllowModifyByInteraction": false
              },
              "HealthConfig": { "Enabled": false, "Host": "127.0.0.1", "Port": 52000 },
              "RpcConfig": { "Local": { "Enabled": false, "Host": "127.0.0.1", "Port": 52000 }, "Remote": {} },
              "MonitorOptions": {},
              "GuildConfigs": {
                "1000": {
                  "DashboardChannelId": {{dashboardChannelId}},
                  "AlertChannelId": {{alertChannelId}},
                  "MentionMaintainerOnCritical": {{mentionOnCritical.ToString().ToLowerInvariant()}},
                  "MaintainerRoleIds": {{maintainerRoleIdsJson}},
                  "MaintainerIds": {{maintainerIdsJson}},
                  "DirectMessageMaintainerOnCritical": {{dmOnCritical.ToString().ToLowerInvariant()}}
                }
              }
            }
            """;
        File.WriteAllText(path, json);
        return new ConfigLoader<HealthMonitorConfig>(TestLoggers.Create(), path);
    }

    [Fact]
    public async Task PublishAsync_SendsOnlyToAlertChannel_MentionsAndDmsOnCritical()
    {
        using var dir = new TempDirectory();
        var configLoader = CreateConfigLoader(
            dir,
            dashboardChannelId: 200UL,
            alertChannelId: 300UL,
            maintainerId: 999UL,
            mentionOnCritical: true,
            dmOnCritical: true);

        var sender = new FakeNotificationSender();
        var notifier = new AlertNotifier(TestLoggers.Create(), configLoader, sender);

        var criticalAlert = new MonitorAlertEvent(
            MonitorAlertKind.BotOffline,
            "Lunarium.Bot.Ticket",
            "Lunarium.Bot.Ticket",
            "lunariumbot-ticket.service",
            4242,
            IncidentSeverity.Critical,
            IsRecovery: false,
            Title: "心跳失联",
            Detail: "active (running) 但无心跳",
            OccurredAt: DateTimeOffset.UtcNow,
            SuppressedCount: 2);

        await notifier.PublishAsync(criticalAlert, CancellationToken.None);

        var sent = Assert.Single(sender.ChannelAlerts);
        Assert.Equal(300UL, sent.ChannelId);
        Assert.NotEqual(200UL, sent.ChannelId);
        Assert.NotNull(sent.AllowedMentions.UserIds);
        Assert.Equal([999UL], sent.AllowedMentions.UserIds);

        var container = Assert.Single(sent.Component.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Red, container.AccentColor);
        Assert.Contains(container.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("[P0]"));
        Assert.Contains(container.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("<@999>"));
        Assert.Contains(container.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("2"));

        var dm = Assert.Single(sender.DirectMessages);
        Assert.Equal(999UL, dm.UserId);
    }

    [Fact]
    public async Task PublishAsync_DoesNotMentionOrDmOnWarningOrRecovery_AndSwallowsChannelError()
    {
        using var dir = new TempDirectory();
        var configLoader = CreateConfigLoader(
            dir,
            dashboardChannelId: 200UL,
            alertChannelId: 300UL,
            maintainerId: 999UL,
            mentionOnCritical: true,
            dmOnCritical: true);

        var sender = new FakeNotificationSender();
        var notifier = new AlertNotifier(TestLoggers.Create(), configLoader, sender);

        await notifier.PublishAsync(
            new MonitorAlertEvent(
                MonitorAlertKind.JobMissed,
                "Bot1",
                "Bot1",
                null,
                100,
                IncidentSeverity.Warning,
                IsRecovery: false,
                Title: "漏调度",
                Detail: null,
                OccurredAt: DateTimeOffset.UtcNow),
            CancellationToken.None);

        await notifier.PublishAsync(
            new MonitorAlertEvent(
                MonitorAlertKind.BotRecovered,
                "Bot1",
                "Bot1",
                null,
                100,
                IncidentSeverity.Info,
                IsRecovery: true,
                Title: "已恢复",
                Detail: null,
                OccurredAt: DateTimeOffset.UtcNow,
                DowntimeDuration: TimeSpan.FromMinutes(3)),
            CancellationToken.None);

        Assert.Equal(2, sender.ChannelAlerts.Count);
        Assert.Empty(sender.DirectMessages);
        Assert.All(sender.ChannelAlerts, a => Assert.Same(AllowedMentions.None, a.AllowedMentions));

        var recoveryContainer = Assert.Single(sender.ChannelAlerts[1].Component.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.DarkGreen, recoveryContainer.AccentColor);
        Assert.Contains(recoveryContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("[恢复]"));

        // 频道发送异常不应向外抛出
        sender.ThrowOnChannelSend = true;
        await notifier.PublishAsync(
            new MonitorAlertEvent(
                MonitorAlertKind.BotOffline,
                "Bot1",
                "Bot1",
                null,
                100,
                IncidentSeverity.Critical,
                IsRecovery: false,
                Title: "失联",
                Detail: null,
                OccurredAt: DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Single(sender.DirectMessages);
    }

    [Fact]
    public async Task PublishAsync_MentionsDeduplicatedConfiguredUsersAndRoles_AndRespectsSwitchAndSeverity()
    {
        using var dir1 = new TempDirectory();
        var configWithPrimary = CreateConfigLoader(
            dir1,
            dashboardChannelId: 200UL,
            alertChannelId: 300UL,
            maintainerId: 999UL,
            mentionOnCritical: true,
            dmOnCritical: false,
            maintainerRoleIdsJson: "[5001, 5002, 5001]",
            maintainerIdsJson: "[999, 6001, 6001]");

        var sender1 = new FakeNotificationSender();
        var notifier1 = new AlertNotifier(TestLoggers.Create(), configWithPrimary, sender1);

        var criticalAlert = new MonitorAlertEvent(
            MonitorAlertKind.BotOffline,
            "Bot1",
            "Bot1",
            null,
            100,
            IncidentSeverity.Critical,
            IsRecovery: false,
            Title: "宕机",
            Detail: null,
            OccurredAt: DateTimeOffset.UtcNow);

        await notifier1.PublishAsync(criticalAlert, CancellationToken.None);

        var sent1 = Assert.Single(sender1.ChannelAlerts);
        Assert.Null(sent1.AllowedMentions.AllowedTypes);
        Assert.Equal([999UL, 6001UL], sent1.AllowedMentions.UserIds);
        Assert.Equal([5001UL, 5002UL], sent1.AllowedMentions.RoleIds);
        var container1 = Assert.Single(sent1.Component.Components.OfType<ContainerComponent>());
        Assert.Contains(
            container1.Components.OfType<TextDisplayComponent>(),
            t => t.Content == "通知维护者: <@&5001> <@&5002> <@999> <@6001>");

        // PrimaryMaintainerId 为 0 时仍应 @ 配置的角色和用户
        using var dir2 = new TempDirectory();
        var configWithoutPrimary = CreateConfigLoader(
            dir2,
            dashboardChannelId: 200UL,
            alertChannelId: 300UL,
            maintainerId: 0UL,
            mentionOnCritical: true,
            dmOnCritical: false,
            maintainerRoleIdsJson: "[7001]",
            maintainerIdsJson: "[8001]");

        var sender2 = new FakeNotificationSender();
        var notifier2 = new AlertNotifier(TestLoggers.Create(), configWithoutPrimary, sender2);
        await notifier2.PublishAsync(criticalAlert, CancellationToken.None);

        var sent2 = Assert.Single(sender2.ChannelAlerts);
        Assert.Null(sent2.AllowedMentions.AllowedTypes);
        Assert.Equal([8001UL], sent2.AllowedMentions.UserIds);
        Assert.Equal([7001UL], sent2.AllowedMentions.RoleIds);
        var container2 = Assert.Single(sent2.Component.Components.OfType<ContainerComponent>());
        Assert.Contains(
            container2.Components.OfType<TextDisplayComponent>(),
            t => t.Content == "通知维护者: <@&7001> <@8001>");

        // 关闭开关、Warning 或 Recovery 均不得 @ 任何用户或角色
        using var dir3 = new TempDirectory();
        var configDisabled = CreateConfigLoader(
            dir3,
            dashboardChannelId: 200UL,
            alertChannelId: 300UL,
            maintainerId: 999UL,
            mentionOnCritical: false,
            dmOnCritical: false,
            maintainerRoleIdsJson: "[5001]",
            maintainerIdsJson: "[6001]");

        var sender3 = new FakeNotificationSender();
        var notifier3 = new AlertNotifier(TestLoggers.Create(), configDisabled, sender3);
        await notifier3.PublishAsync(criticalAlert, CancellationToken.None);
        await notifier1.PublishAsync(
            criticalAlert with { Severity = IncidentSeverity.Warning },
            CancellationToken.None);
        await notifier1.PublishAsync(
            criticalAlert with { IsRecovery = true },
            CancellationToken.None);

        Assert.Same(AllowedMentions.None, sender3.ChannelAlerts.Single().AllowedMentions);
        Assert.Same(AllowedMentions.None, sender1.ChannelAlerts[1].AllowedMentions);
        Assert.Same(AllowedMentions.None, sender1.ChannelAlerts[2].AllowedMentions);
    }
}
