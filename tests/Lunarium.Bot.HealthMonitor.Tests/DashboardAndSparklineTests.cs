using Discord;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.HealthMonitor.Dashboard;
using Lunarium.Bot.HealthMonitor.HostMetrics;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Probing;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class DashboardAndSparklineTests
{
    private sealed class FakeDashboardGateway : IDashboardDiscordGateway
    {
        private ulong _nextId = 1000;

        public List<(ulong ChannelId, Embed Embed, MessageComponent Components)> SentEmbeds { get; } = [];
        public List<(ulong ChannelId, ulong MessageId, Embed Embed)> EditedEmbeds { get; } = [];
        public List<(ulong ChannelId, MessageComponent Components)> SentComponents { get; } = [];
        public List<(ulong ChannelId, ulong MessageId, MessageComponent Components)> EditedComponents { get; } = [];
        public List<(ulong ChannelId, ulong MessageId)> DeletedMessages { get; } = [];

        public HashSet<ulong> MissingMessageIds { get; } = [];

        public Task<ulong?> SendEmbedAsync(ulong channelId, Embed embed, MessageComponent components, CancellationToken cancellationToken)
        {
            var id = ++_nextId;
            SentEmbeds.Add((channelId, embed, components));
            return Task.FromResult<ulong?>(id);
        }

        public Task<DashboardEditOutcome> EditEmbedAsync(ulong channelId, ulong messageId, Embed embed, MessageComponent components, CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(messageId))
            {
                return Task.FromResult(DashboardEditOutcome.NotFound);
            }

            EditedEmbeds.Add((channelId, messageId, embed));
            return Task.FromResult(DashboardEditOutcome.Succeeded);
        }

        public Task<ulong?> SendComponentsAsync(ulong channelId, MessageComponent components, CancellationToken cancellationToken)
        {
            var id = ++_nextId;
            SentComponents.Add((channelId, components));
            return Task.FromResult<ulong?>(id);
        }

        public Task<DashboardEditOutcome> EditComponentsAsync(ulong channelId, ulong messageId, MessageComponent components, CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(messageId))
            {
                return Task.FromResult(DashboardEditOutcome.NotFound);
            }

            EditedComponents.Add((channelId, messageId, components));
            return Task.FromResult(DashboardEditOutcome.Succeeded);
        }

        public Task DeleteMessageAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken)
        {
            DeletedMessages.Add((channelId, messageId));
            return Task.CompletedTask;
        }
    }

    private sealed class StaticSampler : IHostMetricsSampler
    {
        public SystemInfo ReadStaticInfo(string diskMountPath) => new()
        {
            OsVersion = "Ubuntu 24.04",
            KernelVersion = "6.8.0",
            DotNetVersion = ".NET 11.0",
            HostName = "prod-vps",
            Cpu = "Intel Xeon",
            CpuCount = 4,
            MemTotalMb = 4096,
            SwapTotalMb = 0,
            DiskTotalMb = 40960,
            DiskMountPath = diskMountPath,
        };

        public CpuTicksSnapshot? ReadCpuTicks() => new(1000, 700);
        public LoadAvg? ReadLoadAvg() => new(0.55, 0.44, 0.33);
        public MemorySnapshot? ReadMemory() => new(4096, 1024, 3072, 512, 512, 0, 0);
        public DiskSnapshot? ReadDisk(string mountPath) => new(mountPath, 40960, 20480, 20480);
        public TimeSpan? ReadUptime() => TimeSpan.FromDays(3).Add(TimeSpan.FromHours(5));
    }

    private static BotRuntimeSnapshot CreateBotSnapshot(
        string botId = "Lunarium.Bot.Ticket",
        BotHealthStatus status = BotHealthStatus.Online,
        IReadOnlyList<ActiveIncidentSnapshot>? incidents = null)
    {
        var now = new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero);
        return new BotRuntimeSnapshot(
            BotId: botId,
            BinName: botId,
            Version: "abc1234",
            StartupId: "s-1",
            Pid: 4242,
            SystemdUnit: "lunariumbot-ticket.service",
            StartedAt: now.AddHours(-2),
            LastHeartbeatAt: now.AddSeconds(-5),
            Status: status,
            RestartCount: 1,
            MutedUntil: null,
            DuplicateConflictWarning: status == BotHealthStatus.DuplicateConflict ? "PID 冲突" : null,
            LatestHeartbeat: new HeartbeatSnapshot("Connected", 40, 128L * 1024 * 1024, 32L * 1024 * 1024, 18, now, now),
            Jobs:
            [
                new JobStateSnapshot("archive-cycle", "定期归档", false, null, null, null, now.AddMinutes(-5), 250, true, false, "已归档 2 帖", null, now.AddMinutes(10), false, false),
            ],
            JobHistory:
            [
                new JobHistoryRecord("archive-cycle", "e-1", "定期归档", now.AddMinutes(-6), now.AddMinutes(-5), 250, true, false, "已归档 2 帖", null),
            ],
            ActiveIncidents: incidents ?? [],
            IncidentHistory: [],
            CardMessages: []);
    }

    private static ConfigLoader<HealthMonitorConfig> CreateConfigLoader(TempDirectory dir, ulong guildId, ulong dashId, ulong alertId)
    {
        var path = Path.Combine(dir.Path, "appsettings.json");
        var json = $$"""
            {
              "DeployerConfig": {
                "DeployerIds": [100000000000000001],
                "PrimaryMaintainerId": 100000000000000001,
                "LogChannelId": 0,
                "AllowModifyByInteraction": false
              },
              "HealthConfig": { "Enabled": false, "Host": "127.0.0.1", "Port": 52000 },
              "RpcConfig": { "Local": { "Enabled": false, "Host": "127.0.0.1", "Port": 52000 }, "Remote": {} },
              "MonitorOptions": { "DashboardRefreshSeconds": 60 },
              "GuildConfigs": {
                "{{guildId}}": {
                  "DashboardChannelId": {{dashId}},
                  "AlertChannelId": {{alertId}},
                  "MentionMaintainerOnCritical": true,
                  "DirectMessageMaintainerOnCritical": false
                }
              }
            }
            """;
        File.WriteAllText(path, json);
        return new ConfigLoader<HealthMonitorConfig>(TestLoggers.Create(), path);
    }

    [Fact]
    public void SparklineFormatter_RendersEmptyZeroMidFullAndSwapDisabled()
    {
        var buckets5 = new TimelineBuckets([null, 0, 50, 100, 25], 25, 100);
        Assert.Equal("·⡀⣦⣿⣄", SparklineFormatter.FormatBuckets(buckets5));

        var buckets12 = new TimelineBuckets(Enumerable.Repeat<double?>(50, 12).ToArray(), 50, 50);
        Assert.Equal(12, SparklineFormatter.FormatBuckets(buckets12).Length);

        Assert.Equal(new string(' ', 10), SparklineFormatter.FormatProgressBar(null));
        Assert.Equal(new string(' ', 10), SparklineFormatter.FormatProgressBar(0));
        var bar28 = SparklineFormatter.FormatProgressBar(28);
        Assert.Equal("██▊       ", bar28);
        Assert.Equal(10, bar28.Length);
        var bar50 = SparklineFormatter.FormatProgressBar(50);
        Assert.Equal("█████     ", bar50);
        Assert.Equal(10, bar50.Length);
        Assert.Equal("██████████", SparklineFormatter.FormatProgressBar(100));

        var metrics = new HostMetricsSnapshot(
            StaticInfo: new SystemInfo
            {
                OsVersion = "Ubuntu",
                KernelVersion = "6.8",
                DotNetVersion = ".NET 11",
                HostName = "vps",
                Cpu = "Xeon",
                CpuCount = 2,
                MemTotalMb = 4096,
                SwapTotalMb = 0,
                DiskTotalMb = 40960,
                DiskMountPath = "/",
            },
            LastSampledAt: DateTimeOffset.UtcNow,
            SystemUptime: TimeSpan.FromHours(5),
            LatestSample: new SystemSample(
                DateTimeOffset.UtcNow,
                24,
                new LoadAvg(0.2, 0.3, 0.4),
                new MemorySnapshot(4096, 2048, 2048, 1024, 512, 0, 0),
                new DiskSnapshot("/", 40960, 11469, 29491)),
            SampleCount: 1,
            CpuTimeline: new TimelineBuckets([null, null, null, null, 24], 24, 62),
            MemoryTimeline: new TimelineBuckets([null, null, null, null, 50], 50, 50),
            SwapTimeline: new TimelineBuckets([null, null, null, null, null], null, null),
            DiskTimeline: new TimelineBuckets([null, null, null, null, 28], 28, 28));

        var diskLine = SparklineFormatter.FormatDiskProgressLine(metrics);
        Assert.Equal("DISK `██▊       ` 28% (11.2 / 40.0 GB)", diskLine);

        var cpuValue = SparklineFormatter.FormatCpuFieldValue(metrics);
        Assert.Equal("····⣄ 24%\n1h 峰 62%", cpuValue);
        Assert.DoesNotContain('`', cpuValue);

        var memValue = SparklineFormatter.FormatMemoryFieldValue(metrics);
        Assert.Equal("····⣦ 50%\n2.0 / 4.0 GB", memValue);
        Assert.DoesNotContain('`', memValue);

        var swapValue = SparklineFormatter.FormatSwapFieldValue(metrics);
        Assert.Equal("····· N/A\n未启用", swapValue);
        Assert.DoesNotContain('`', swapValue);
    }

    [Fact]
    public void DashboardMessageBuilder_BuildsSystemEmbedAndBotV2Cards()
    {
        var now = new DateTimeOffset(2026, 12, 25, 4, 0, 0, TimeSpan.Zero);
        var hostMetrics = new HostMetricsService(TestLoggers.Create(), new StaticSampler(), new DashboardDirtyQueue(), new MonitorOptions());
        hostMetrics.SampleOnce();
        var metrics = hostMetrics.GetSnapshot();

        var onlineBot = CreateBotSnapshot("BotOnline", BotHealthStatus.Online);
        var offlineBot = CreateBotSnapshot(
            "BotOffline",
            BotHealthStatus.Offline,
            incidents:
            [
                new ActiveIncidentSnapshot("k1", "AI", IncidentSeverity.Critical, "鉴权失败", "401", now, now, 2, 1),
            ]);

        var (embed, refreshComp) = DashboardMessageBuilder.BuildSystemDashboard(metrics, [onlineBot, offlineBot], now);
        Assert.Equal("🖥️ 宿主机与服务健康监控面板", embed.Title);
        Assert.Equal(Color.Red, embed.Color);
        Assert.Contains("🖥️ 系统信息", embed.Description);
        Assert.Contains("报告于: <t:", embed.Description);
        Assert.Contains("挂载点: / · 共监控 2 个服务", embed.Description);
        Assert.Contains("DISK `", embed.Description);
        Assert.DoesNotContain("```", embed.Description);
        Assert.Null(embed.Footer);

        Assert.Equal(9, embed.Fields.Length);
        Assert.All(embed.Fields, f => Assert.True(f.Inline));
        Assert.Equal(
            [
                "💿 OS 版本",
                "💽 内核版本",
                "⚙️ .Net Runtime",
                "⚡ CPU (4C)",
                "🧠 MEM",
                "🔄 SWAP",
                "LoadAvg (1/5/15m)",
                "系统运行时间",
                "最近采样",
            ],
            embed.Fields.Select(f => f.Name).ToArray());
        Assert.All(embed.Fields, f =>
        {
            Assert.DoesNotContain("`", f.Value);
            Assert.DoesNotContain("```", f.Value);
        });
        Assert.Equal("0.55 / 0.44 / 0.33", embed.Fields[6].Value);

        var refreshRow = Assert.Single(refreshComp.Components.OfType<ActionRowComponent>());
        var refreshBtn = Assert.Single(refreshRow.Components.OfType<ButtonComponent>());
        Assert.Equal(DashboardCustomIds.RefreshAll, refreshBtn.CustomId);

        // Online 卡片：绿色 Accent，移除按钮禁用
        var onlineCard = DashboardMessageBuilder.BuildBotCard(onlineBot, now);
        var onlineContainer = Assert.Single(onlineCard.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.DarkGreen, onlineContainer.AccentColor);
        var onlineHeader = onlineContainer.Components.OfType<TextDisplayComponent>().First().Content.Replace("\r\n", "\n");
        Assert.Contains("Unit: `lunariumbot-ticket.service` | 版本: `abc1234`\n", onlineHeader);
        Assert.Contains("PID: `4242` | 重启: `1`\n", onlineHeader);
        Assert.Contains("运行时长: `2h 0m` | 最后心跳: <t:", onlineHeader);
        var onlineButtons = onlineContainer.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components.OfType<ButtonComponent>()).ToList();
        Assert.True(onlineButtons.Single(b => b.CustomId == DashboardCustomIds.RemovePrefix + "BotOnline").IsDisabled);

        // Offline 卡片：红色 Accent，移除按钮启用，包含 P0 标记
        var offlineCard = DashboardMessageBuilder.BuildBotCard(offlineBot, now);
        var offlineContainer = Assert.Single(offlineCard.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Red, offlineContainer.AccentColor);
        var offlineButtons = offlineContainer.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components.OfType<ButtonComponent>()).ToList();
        Assert.False(offlineButtons.Single(b => b.CustomId == DashboardCustomIds.RemovePrefix + "BotOffline").IsDisabled);
        Assert.Contains(offlineContainer.Components.OfType<TextDisplayComponent>(), t => t.Content.Contains("[P0]"));

        // 超长 BotId 不会抛异常且禁用按钮
        var longBot = CreateBotSnapshot(new string('b', 110), BotHealthStatus.Offline);
        var longCard = DashboardMessageBuilder.BuildBotCard(longBot, now);
        var longContainer = Assert.Single(longCard.Components.OfType<ContainerComponent>());
        var longButtons = longContainer.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components.OfType<ButtonComponent>()).ToList();
        Assert.All(longButtons, b => Assert.True(b.IsDisabled));
    }

    [Fact]
    public async Task DashboardRenderer_SendsEditsRebuildsOn404_AndRemovesCards()
    {
        using var dir = new TempDirectory();
        var configLoader = CreateConfigLoader(dir, guildId: 100UL, dashId: 200UL, alertId: 300UL);
        await using var store = TestRegistryFactory.CreateStore(dir, "DashRegistry");
        var dirtyQueue = new DashboardDirtyQueue();
        var registry = new BotRegistryService(
            TestLoggers.Create(),
            store,
            configLoader.Value.MonitorOptions,
            new FakeLivenessChecker(),
            new RecordingAlertSink(),
            dirtyQueue);
        var metrics = new HostMetricsService(TestLoggers.Create(), new StaticSampler(), dirtyQueue, configLoader.Value.MonitorOptions);
        metrics.SampleOnce();

        await registry.HandleRegisterAsync(new BotRegisterRequest
        {
            BotId = "BotA",
            BinName = "BotA",
            Version = "v1",
            StartupId = "s-1",
            Pid = 123,
            StartedAt = DateTimeOffset.UtcNow,
        });

        var gateway = new FakeDashboardGateway();
        await using var renderer = new DashboardRenderer(
            TestLoggers.Create(),
            configLoader,
            registry,
            metrics,
            dirtyQueue,
            gateway);

        // 1. 首次刷新：发送系统面板 + BotA 卡片并落盘 ID
        await renderer.RefreshAllAsync();
        Assert.Single(gateway.SentEmbeds);
        Assert.Single(gateway.SentComponents);
        var sysBinding = Assert.Single(registry.GetGuildDashboardBindings());
        Assert.True(registry.TryGetSnapshot("BotA", out var snap1));
        var cardBinding = Assert.Single(snap1.CardMessages);

        // 2. 二次刷新：原地编辑，不新增消息
        await renderer.RefreshAllAsync();
        Assert.Single(gateway.SentEmbeds);
        Assert.Single(gateway.SentComponents);
        Assert.Single(gateway.EditedEmbeds);
        Assert.Single(gateway.EditedComponents);

        // 3. 模拟消息被手动删除（404）：自动重建并更新持久化 ID
        gateway.MissingMessageIds.Add(sysBinding.SystemMessageId);
        gateway.MissingMessageIds.Add(cardBinding.MessageId);
        await renderer.RefreshAllAsync();
        Assert.Equal(2, gateway.SentEmbeds.Count);
        Assert.Equal(2, gateway.SentComponents.Count);
        var updatedSysBinding = Assert.Single(registry.GetGuildDashboardBindings());
        Assert.NotEqual(sysBinding.SystemMessageId, updatedSysBinding.SystemMessageId);
        Assert.True(registry.TryGetSnapshot("BotA", out var snap2));
        var updatedCardBinding = Assert.Single(snap2.CardMessages);
        Assert.NotEqual(cardBinding.MessageId, updatedCardBinding.MessageId);

        // 4. 清理 Bot 卡片
        await renderer.RemoveBotCardsAsync(snap2.CardMessages);
        var deleted = Assert.Single(gateway.DeletedMessages);
        Assert.Equal((200UL, updatedCardBinding.MessageId), deleted);
    }

    [Fact]
    public void BuildDiagnosticDetailCard_ReflectsOnlineDegradedAndOfflineStatesAccurately()
    {
        var unitStatus = new SystemdUnitStatus(
            UnitName: "lunariumbot-archive.service",
            ActiveState: "active",
            SubState: "running",
            Result: "success",
            ExecMainPid: 4242,
            ExecMainStatus: 0,
            ExecMainCode: 0,
            NRestarts: 0,
            ActiveEnterTimestamp: null,
            MemoryCurrentBytes: 174_247_936);

        var detail = new BotDiagnosticDetail(
            IsSystemdManaged: true,
            UnitName: unitStatus.UnitName,
            UnitStatus: unitStatus,
            Diagnosis: SystemdProbe.DiagnoseUnit(unitStatus, recentLogs: null),
            RecentLogs: null);

        // Online + active/running -> 绿色运行正常，不误报心跳中断/假死
        var onlineCard = DashboardMessageBuilder.BuildDiagnosticDetailCard(
            CreateBotSnapshot(status: BotHealthStatus.Online),
            detail);
        var onlineContainer = Assert.Single(onlineCard.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.DarkGreen, onlineContainer.AccentColor);
        var onlineText = string.Join('\n', onlineContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content));
        Assert.Contains("运行正常", onlineText);
        Assert.DoesNotContain("心跳中断", onlineText);
        Assert.DoesNotContain("假死", onlineText);

        // Degraded + active/running -> 金色降级态，不误报心跳中断/假死
        var degradedCard = DashboardMessageBuilder.BuildDiagnosticDetailCard(
            CreateBotSnapshot(status: BotHealthStatus.Degraded),
            detail);
        var degradedContainer = Assert.Single(degradedCard.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Gold, degradedContainer.AccentColor);
        var degradedText = string.Join('\n', degradedContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content));
        Assert.Contains("降级态", degradedText);
        Assert.DoesNotContain("心跳中断", degradedText);
        Assert.DoesNotContain("假死", degradedText);

        // Offline + active/running -> 仍保持红色假死根因诊断
        var offlineCard = DashboardMessageBuilder.BuildDiagnosticDetailCard(
            CreateBotSnapshot(status: BotHealthStatus.Offline),
            detail);
        var offlineContainer = Assert.Single(offlineCard.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Red, offlineContainer.AccentColor);
        var offlineText = string.Join('\n', offlineContainer.Components.OfType<TextDisplayComponent>().Select(t => t.Content));
        Assert.Contains("进程存活但心跳中断，疑似假死或死锁", offlineText);
    }
}
