using Discord;
using Discord.WebSocket;

using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Framework.Tests.TestSupport;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.Framework.Tests.Notifications;

public sealed class OpsAlertNotifierAndCardTests
{
    private sealed class FakeTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeNotificationSender : IDiscordNotificationSender
    {
        public List<(ulong ChannelId, MessageComponent Component, AllowedMentions AllowedMentions)> ChannelMessages { get; } = [];
        public List<(ulong UserId, MessageComponent Component, AllowedMentions AllowedMentions)> DirectMessages { get; } = [];

        public Task<IUserMessage?> SendChannelComponentAsync(
            ulong channelId,
            MessageComponent component,
            AllowedMentions? allowedMentions = null,
            CancellationToken cancellationToken = default)
        {
            ChannelMessages.Add((channelId, component, allowedMentions ?? AllowedMentions.None));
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
            DirectMessages.Add((userId, component, allowedMentions ?? AllowedMentions.None));
            return Task.FromResult(true);
        }
    }

    private sealed class SucceedingFakeSender : IDiscordNotificationSender
    {
        public List<(ulong ChannelId, MessageComponent Component, AllowedMentions AllowedMentions)> ChannelMessages { get; } = [];
        public List<(ulong UserId, MessageComponent Component, AllowedMentions AllowedMentions)> DirectMessages { get; } = [];

        public Task<IUserMessage?> SendChannelComponentAsync(
            ulong channelId,
            MessageComponent component,
            AllowedMentions? allowedMentions = null,
            CancellationToken cancellationToken = default)
        {
            ChannelMessages.Add((channelId, component, allowedMentions ?? AllowedMentions.None));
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
            DirectMessages.Add((userId, component, allowedMentions ?? AllowedMentions.None));
            return Task.FromResult(true);
        }
    }

    [Fact]
    public void OpsAlertCardBuilder_RendersSeveritiesRecoverySourceTagAndMentionOnlyOnCritical()
    {
        var occurredAt = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

        var critical = OpsAlertCardBuilder.Build(
            new OpsAlertCard(
                IncidentSeverity.Critical,
                IsRecovery: false,
                Title: "数据库崩溃",
                BotId: "Lunarium.Bot.Ticket",
                Pid: 1234,
                SystemdUnit: "lunariumbot-ticket.service",
                SourceTag: "本地回退",
                Category: "DB",
                Detail: "connection refused",
                OccurredAt: occurredAt,
                SuppressedCount: 3),
            mentionUserId: 999UL);

        var criticalContainer = Assert.Single(critical.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Red, criticalContainer.AccentColor);
        var criticalTexts = criticalContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content).ToList();
        Assert.Contains(criticalTexts, t => t.Contains("[P0][本地回退] 数据库崩溃"));
        Assert.Contains(criticalTexts, t => t.Contains("`1234`") && t.Contains("lunariumbot-ticket.service"));
        Assert.Contains(criticalTexts, t => t.Contains("`DB`"));
        Assert.Contains(criticalTexts, t => t.Contains("`3`"));
        Assert.Contains(criticalTexts, t => t.Contains("<@999>"));

        var error = OpsAlertCardBuilder.Build(
            new OpsAlertCard(IncidentSeverity.Error, false, "错误", "BotA"),
            mentionUserId: 999UL);
        var errorContainer = Assert.Single(error.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Orange, errorContainer.AccentColor);
        Assert.Contains(errorContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("[P1]"));
        Assert.DoesNotContain(errorContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("<@999>"));

        var warning = OpsAlertCardBuilder.Build(
            new OpsAlertCard(IncidentSeverity.Warning, false, "警告", "BotA"),
            mentionUserId: 999UL);
        var warningContainer = Assert.Single(warning.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Gold, warningContainer.AccentColor);
        Assert.Contains(warningContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("[P2]"));

        var info = OpsAlertCardBuilder.Build(
            new OpsAlertCard(IncidentSeverity.Info, false, "提示", "BotA"),
            mentionUserId: 999UL);
        var infoContainer = Assert.Single(info.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Blue, infoContainer.AccentColor);
        Assert.Contains(infoContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("[P3]"));

        var recovery = OpsAlertCardBuilder.Build(
            new OpsAlertCard(
                IncidentSeverity.Critical,
                IsRecovery: true,
                Title: "数据库恢复",
                BotId: "Lunarium.Bot.Ticket",
                SourceTag: "本地回退",
                DowntimeDuration: TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(12)),
            mentionUserId: 999UL);
        var recoveryContainer = Assert.Single(recovery.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.DarkGreen, recoveryContainer.AccentColor);
        var recoveryTexts = recoveryContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content).ToList();
        Assert.Contains(recoveryTexts, t => t.Contains("[恢复][本地回退] 数据库恢复"));
        Assert.Contains(recoveryTexts, t => t.Contains("3m 12s"));
        Assert.DoesNotContain(recoveryTexts, t => t.Contains("<@999>"));

        var multiMention = OpsAlertCardBuilder.Build(
            new OpsAlertCard(IncidentSeverity.Critical, false, "多重告警", "BotA"),
            mentionUserIds: [0UL, 111UL, 222UL, 111UL],
            mentionRoleIds: [0UL, 333UL, 444UL, 333UL]);
        var multiContainer = Assert.Single(multiMention.Components.OfType<ContainerComponent>());
        var mentionLine = multiContainer.Components.OfType<TextDisplayComponent>()
            .Select(t => t.Content)
            .Single(t => t.StartsWith("通知维护者:"));
        Assert.Equal("通知维护者: <@&333> <@&444> <@111> <@222>", mentionLine);

        var nonCriticalMulti = OpsAlertCardBuilder.Build(
            new OpsAlertCard(IncidentSeverity.Error, false, "非高优", "BotA"),
            mentionUserIds: [111UL],
            mentionRoleIds: [333UL]);
        var nonCriticalContainer = Assert.Single(nonCriticalMulti.Components.OfType<ContainerComponent>());
        Assert.DoesNotContain(nonCriticalContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("通知维护者"));

        var recoveryMulti = OpsAlertCardBuilder.Build(
            new OpsAlertCard(IncidentSeverity.Critical, true, "恢复", "BotA"),
            mentionUserIds: [111UL],
            mentionRoleIds: [333UL]);
        var recoveryMultiContainer = Assert.Single(recoveryMulti.Components.OfType<ContainerComponent>());
        Assert.DoesNotContain(recoveryMultiContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("通知维护者"));
    }

    [Fact]
    public void OpsAlertCardBuilder_LayoutSeparatesFooterTime_DeduplicatesBot_AndUsesMultilineFields()
    {
        var occurredAt = new DateTimeOffset(2026, 12, 25, 9, 8, 9, TimeSpan.Zero);
        var expectedStart = new DateTimeOffset(2026, 12, 25, 9, 18, 29, TimeSpan.Zero);
        var occurredUnix = occurredAt.ToUnixTimeSeconds();
        var expectedUnix = expectedStart.ToUnixTimeSeconds();

        Assert.Equal(
            $"<t:{expectedUnix}:R> | <t:{expectedUnix}:d> <t:{expectedUnix}:T>",
            OpsAlertCardBuilder.FormatDiscordTimestamp(expectedStart));

        // 1. 标题包含 BotId 时正文不再重复 **Bot**，Metadata 与结构化详情逐行换行，顶部/底部分隔线分开时间页脚
        var jobMissed = OpsAlertCardBuilder.Build(
            new OpsAlertCard(
                IncidentSeverity.Warning,
                IsRecovery: false,
                Title: "Lunarium.Bot.Archive 任务 [定时归档巡检] 疑似漏调度",
                BotId: "Lunarium.Bot.Archive",
                Pid: 4056191,
                SystemdUnit: "lunariumbot-archive.service",
                Detail: $"**预期启动**: {OpsAlertCardBuilder.FormatDiscordTimestamp(expectedStart)}\n**宽限**: `180s`",
                OccurredAt: occurredAt));

        var container = Assert.Single(jobMissed.Components.OfType<ContainerComponent>());
        Assert.Equal(2, container.Components.OfType<SeparatorComponent>().Count());
        var texts = container.Components.OfType<TextDisplayComponent>().Select(t => t.Content).ToList();
        Assert.Equal(3, texts.Count);
        Assert.Contains("Lunarium.Bot.Archive 任务 [定时归档巡检] 疑似漏调度", texts[0]);
        Assert.DoesNotContain("**Bot**:", texts[1]);
        Assert.Equal(
            $"**Unit**: `lunariumbot-archive.service`\n**PID**: `4056191`\n**预期启动**: <t:{expectedUnix}:R> | <t:{expectedUnix}:d> <t:{expectedUnix}:T>\n**宽限**: `180s`",
            texts[1].Replace("\r\n", "\n"));
        Assert.Equal($"-# 时间: <t:{occurredUnix}:R> | <t:{occurredUnix}:d> <t:{occurredUnix}:T>", texts[2]);

        // 2. 标题不含 BotId 时正文保留 **Bot** 独立一行
        var withoutBotInTitle = OpsAlertCardBuilder.Build(
            new OpsAlertCard(
                IncidentSeverity.Error,
                IsRecovery: false,
                Title: "连接超时",
                BotId: "BotAlpha",
                Detail: "raw error text",
                OccurredAt: occurredAt));
        var withoutBotContainer = Assert.Single(withoutBotInTitle.Components.OfType<ContainerComponent>());
        var withoutBotTexts = withoutBotContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content).ToList();
        Assert.Equal("**Bot**: `BotAlpha`\n\nraw error text", withoutBotTexts[1].Replace("\r\n", "\n"));
        Assert.Equal($"-# 时间: <t:{occurredUnix}:R> | <t:{occurredUnix}:d> <t:{occurredUnix}:T>", withoutBotTexts[2]);

        // 3. 正文为空时仅保留 1 条分隔线且不生成空 TextDisplay
        var emptyBody = OpsAlertCardBuilder.Build(
            new OpsAlertCard(
                IncidentSeverity.Info,
                IsRecovery: false,
                Title: "BotOnly 提示",
                BotId: "BotOnly",
                OccurredAt: occurredAt));
        var emptyBodyContainer = Assert.Single(emptyBody.Components.OfType<ContainerComponent>());
        Assert.Single(emptyBodyContainer.Components.OfType<SeparatorComponent>());
        var emptyBodyTexts = emptyBodyContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content).ToList();
        Assert.Equal(2, emptyBodyTexts.Count);
        Assert.All(emptyBodyTexts, t => Assert.False(string.IsNullOrWhiteSpace(t)));
        Assert.Equal($"-# 时间: <t:{occurredUnix}:R> | <t:{occurredUnix}:d> <t:{occurredUnix}:T>", emptyBodyTexts[1]);
    }

    [Fact]
    public async Task OpsAlertNotifier_HandlesDedupeEscalationExpirationRateLimitAndRecovery()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 1, 0, 0, TimeSpan.Zero));
        var sender = new SucceedingFakeSender();
        var notifier = new OpsAlertNotifier(
            TestLoggers.Create("OpsAlertTest"),
            sender,
            new OpsAlertTarget(
                ChannelId: 300UL,
                PrimaryMaintainerId: 999UL,
                MentionMaintainerOnCritical: true,
                DirectMessageOnCritical: true),
            new OpsAlertOptions
            {
                DedupeWindow = TimeSpan.FromMinutes(10),
                MaxAlertsPerMinute = 3,
            },
            clock);

        // 1. 首次 Error 告警发送成功（无 @，无 DM）
        var r1 = await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Error, false, "API 异常", "Bot1"),
            DedupeKey: "api-err"));
        Assert.Equal(OpsAlertDeliveryOutcome.Failed, r1); // FakeSender returns null userMessage; DM not sent for Error
        Assert.Single(sender.ChannelMessages);
        Assert.Same(AllowedMentions.None, sender.ChannelMessages[0].AllowedMentions);
        Assert.Empty(sender.DirectMessages);
        Assert.True(notifier.IsDedupeKeyActive("api-err"));

        // 2. 冷却期内相同严重度抑制并累计次数
        clock.Advance(TimeSpan.FromMinutes(2));
        var r2 = await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Error, false, "API 异常", "Bot1"),
            DedupeKey: "api-err"));
        Assert.Equal(OpsAlertDeliveryOutcome.SuppressedByDedupe, r2);
        Assert.Single(sender.ChannelMessages);

        // 3. 严重度升级（Error -> Critical）穿透冷却，附带合并次数 1，并精确 @ + DM
        clock.Advance(TimeSpan.FromMinutes(1));
        var r3 = await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Critical, false, "API 彻底宕机", "Bot1"),
            DedupeKey: "api-err"));
        Assert.Equal(OpsAlertDeliveryOutcome.Sent, r3); // DM returned true
        Assert.Equal(2, sender.ChannelMessages.Count);
        Assert.Equal([999UL], sender.ChannelMessages[1].AllowedMentions.UserIds);
        Assert.Single(sender.DirectMessages);
        var escalatedContainer = Assert.Single(sender.ChannelMessages[1].Component.Components.OfType<ContainerComponent>());
        Assert.Contains(escalatedContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("`1`"));

        // 4. 冷却过期后再次放行
        clock.Advance(TimeSpan.FromMinutes(11));
        var r4 = await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Error, false, "API 仍异常", "Bot1"),
            DedupeKey: "api-err"));
        Assert.Equal(OpsAlertDeliveryOutcome.Failed, r4);
        Assert.Equal(3, sender.ChannelMessages.Count);

        // 5. 1 分钟内限流上限为 3，再发 2 个不同 Key 后第 3 个被限流
        clock.Advance(TimeSpan.FromSeconds(10));
        await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Error, false, "限流测试-1", "Bot1"),
            DedupeKey: "rl-1"));
        await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Error, false, "限流测试-2", "Bot1"),
            DedupeKey: "rl-2"));
        var rlBlocked = await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Error, false, "限流测试-3", "Bot1"),
            DedupeKey: "rl-3"));
        Assert.Equal(OpsAlertDeliveryOutcome.SuppressedByRateLimit, rlBlocked);
        Assert.False(notifier.IsDedupeKeyActive("rl-3"));

        // 6. 活跃 Key 的恢复消息穿透限流与冷却，携带持续时长
        await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Info, true, "API 已恢复", "Bot1"),
            DedupeKey: "api-err"));
        Assert.False(notifier.IsDedupeKeyActive("api-err"));
        var lastContainer = Assert.Single(sender.ChannelMessages[^1].Component.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.DarkGreen, lastContainer.AccentColor);
        Assert.Contains(lastContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("14m 10s"));

        // 7. 非活跃 Key 的恢复消息直接跳过
        var inactiveRecovery = await notifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Info, true, "未告警过", "Bot1"),
            DedupeKey: "never-active"));
        Assert.Equal(OpsAlertDeliveryOutcome.SkippedNotActiveRecovery, inactiveRecovery);

        // 8. 无任何目标跳过
        var noTargetNotifier = new OpsAlertNotifier(
            TestLoggers.Create("NoTarget"),
            sender,
            new OpsAlertTarget(ChannelId: 0, PrimaryMaintainerId: 0, DirectMessageOnCritical: false),
            timeProvider: clock);
        var noTargetOutcome = await noTargetNotifier.SendAsync(new OpsAlertRequest(
            new OpsAlertCard(IncidentSeverity.Critical, false, "无目标", "Bot1"),
            DedupeKey: "no-target"));
        Assert.Equal(OpsAlertDeliveryOutcome.SkippedNoTarget, noTargetOutcome);
    }

    [Fact]
    public async Task Notifier_BuildsValidV2LoginAndReconnectCards_AndHandlesNotLoggedInSafely()
    {
        var loginCard = Notifier.BuildLoginNotificationComponent(
            botName: "TicketBot",
            botId: 123456UL,
            validGuilds: [("测试服", 1001UL)],
            invalidGuildIds: [9001UL, 9002UL],
            appendDescription: "附加说明",
            occurredAt: new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero));

        var loginContainer = Assert.Single(loginCard.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.DarkGreen, loginContainer.AccentColor);
        var loginTexts = string.Join('\n', loginContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content));
        Assert.Contains("TicketBot", loginTexts);
        Assert.Contains("测试服", loginTexts);
        Assert.Contains("1001", loginTexts);
        Assert.Contains("9001", loginTexts);
        Assert.Contains("9002", loginTexts);
        Assert.Contains("附加说明", loginTexts);

        var reconnectCard = Notifier.BuildReconnectComponent(
            botName: null,
            botId: 0UL,
            latencyLogs: ["[Latency: 42 ms]"],
            connectStateLogs: ["[Event: Connected]"],
            occurredAt: new DateTimeOffset(2026, 12, 25, 2, 5, 0, TimeSpan.Zero));

        var reconnectContainer = Assert.Single(reconnectCard.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Gold, reconnectContainer.AccentColor);
        var reconnectTexts = string.Join('\n', reconnectContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content));
        Assert.Contains("UnknownBot", reconnectTexts);
        Assert.Contains("Latency: 42 ms", reconnectTexts);
        Assert.Contains("Event: Connected", reconnectTexts);

        // 未登录状态下调用 ReConnect / SendLoginNotificationAsync / SendKeyEntryMessageAsync 不抛异常
        using var client = new DiscordSocketClient();
        var notifier = new Notifier(TestLoggers.Create("NotifierSafe"), client);
        await notifier.ReConnect(maintainerId: 999UL);
        await notifier.SendLoginNotificationAsync(statusChannelId: 300UL, DeployGuildList: [1001UL]);
        await notifier.SendKeyEntryMessageAsync(statusChannelId: 300UL, new Framework.Interaction.CustomId("test", "entry", "key1"));
    }
}
