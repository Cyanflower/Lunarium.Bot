using Discord;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.HealthMonitor.Dashboard;
using Lunarium.Bot.HealthMonitor.HostMetrics;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class DashboardAndSparklineTests
{
    private sealed class FakeDashboardGateway : IDashboardDiscordGateway
    {
        private ulong _nextId = 1000;

        public List<(ulong ChannelId, Embed Embed, MessageComponent? Components)> SentEmbeds { get; } = [];
        public List<(ulong ChannelId, ulong MessageId, Embed Embed)> EditedEmbeds { get; } = [];
        public List<(ulong ChannelId, MessageComponent Components)> SentComponents { get; } = [];
        public List<(ulong ChannelId, ulong MessageId, MessageComponent Components)> EditedComponents { get; } = [];
        public List<(ulong ChannelId, ulong MessageId)> DeletedMessages { get; } = [];

        public HashSet<ulong> MissingMessageIds { get; } = [];

        public Task<ulong?> SendEmbedAsync(ulong channelId, Embed embed, MessageComponent? components, CancellationToken cancellationToken)
        {
            var id = ++_nextId;
            SentEmbeds.Add((channelId, embed, components));
            return Task.FromResult<ulong?>(id);
        }

        public Task<DashboardEditOutcome> EditEmbedAsync(ulong channelId, ulong messageId, Embed embed, MessageComponent? components, CancellationToken cancellationToken)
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

        // 0 Bot 占位页：1 页 1 Container，无分隔线与按钮
        var emptyPages = DashboardMessageBuilder.BuildBotSummaryPages([], now);
        var emptyPage = Assert.Single(emptyPages);
        var emptyContainer = Assert.Single(emptyPage.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Blue, emptyContainer.AccentColor);
        Assert.Empty(emptyContainer.Components.OfType<SeparatorComponent>());
        Assert.Empty(emptyContainer.Components.OfType<ActionRowComponent>());

        // 2 Bot（传入逆序验证固定 BotId 字母序）：单页双 Container，独立 AccentColor，无分隔线与按钮
        var pages = DashboardMessageBuilder.BuildBotSummaryPages([offlineBot, onlineBot], now);
        var singlePage = Assert.Single(pages);
        var containers = singlePage.Components.OfType<ContainerComponent>().ToList();
        Assert.Equal(2, containers.Count);
        Assert.All(containers, c =>
        {
            Assert.Empty(c.Components.OfType<SeparatorComponent>());
            Assert.Empty(c.Components.OfType<ActionRowComponent>());
            Assert.Single(c.Components.OfType<TextDisplayComponent>());
        });

        var firstText = containers[0].Components.OfType<TextDisplayComponent>().Single().Content.Replace("\r\n", "\n");
        Assert.Equal(Color.Red, containers[0].AccentColor);
        Assert.Contains("BotOffline", firstText);
        Assert.Contains("Unit: `lunariumbot-ticket.service` | 版本: `abc1234`\n", firstText);
        Assert.Contains("PID: `4242` | 重启: `1`\n", firstText);
        Assert.Contains("运行时长: `2h 0m` | 最后心跳: <t:", firstText);
        Assert.Contains("[P0]", firstText);

        var secondText = containers[1].Components.OfType<TextDisplayComponent>().Single().Content.Replace("\r\n", "\n");
        Assert.Equal(Color.DarkGreen, containers[1].AccentColor);
        Assert.Contains("BotOnline", secondText);

        // 分页规则：7 Bot -> 2 页（6 + 1），13 Bot -> 3 页（6 + 6 + 1）
        var sevenBots = Enumerable.Range(1, 7).Select(i => CreateBotSnapshot($"Bot{i:D2}", BotHealthStatus.Online)).ToList();
        var twoPages = DashboardMessageBuilder.BuildBotSummaryPages(sevenBots, now);
        Assert.Equal(2, twoPages.Count);
        Assert.Equal(6, twoPages[0].Components.OfType<ContainerComponent>().Count());
        Assert.Single(twoPages[1].Components.OfType<ContainerComponent>());

        var thirteenBots = Enumerable.Range(1, 13).Select(i => CreateBotSnapshot($"Bot{i:D2}", BotHealthStatus.Online)).ToList();
        var threePages = DashboardMessageBuilder.BuildBotSummaryPages(thirteenBots, now);
        Assert.Equal(3, threePages.Count);
        Assert.Equal(6, threePages[0].Components.OfType<ContainerComponent>().Count());
        Assert.Equal(6, threePages[1].Components.OfType<ContainerComponent>().Count());
        Assert.Single(threePages[2].Components.OfType<ContainerComponent>());

        // 极限超长内容：6 个 Bot 每页所有 TextDisplay 总字符数严格 ≤ 3800
        var heavyJobs = Enumerable.Range(1, 10)
            .Select(i => new JobStateSnapshot(
                $"job-{i}",
                new string('名', 60) + i,
                false, null, null, null,
                now.AddMinutes(-1), 100, true, false,
                new string('摘', 60), null, now.AddMinutes(5), false, false))
            .ToList();
        var heavyIncidents = Enumerable.Range(1, 6)
            .Select(i => new ActiveIncidentSnapshot(
                $"k-{i}", "Storage", IncidentSeverity.Critical, new string('故', 80), "detail", now, now, 3, 1))
            .ToList();
        var heavyBots = Enumerable.Range(1, 6)
            .Select(i => CreateBotSnapshot($"HeavyBot{i}", i == 1 ? BotHealthStatus.Offline : BotHealthStatus.Online, heavyIncidents) with
            {
                Jobs = heavyJobs,
                DuplicateConflictWarning = new string('警', 240),
            })
            .ToList();
        var heavyPage = Assert.Single(DashboardMessageBuilder.BuildBotSummaryPages(heavyBots, now));
        var heavyTotalLen = heavyPage.Components
            .OfType<ContainerComponent>()
            .SelectMany(c => c.Components.OfType<TextDisplayComponent>())
            .Sum(t => t.Content.Length);
        Assert.True(heavyTotalLen <= 3800, $"预期总字符数 <= 3800，实际为 {heavyTotalLen}");
    }

    [Fact]
    public async Task DashboardRenderer_PaginatesEditsRebuildsOn404_PrunesOverflow_AndCleansLegacyCards()
    {
        using var dir = new TempDirectory();
        var configLoader = CreateConfigLoader(dir, guildId: 100UL, dashId: 200UL, alertId: 300UL);
        await using var store = TestRegistryFactory.CreateStore(dir, "DashRegistry");
        // 预先写入一条旧版独立 Bot 卡片绑定，验证首次刷新自动删除并清理持久化
        store.Set(new MonitorRegistryDocument
        {
            Bots =
            [
                new BotRegistryEntry
                {
                    BotId = "Bot01",
                    BinName = "Bot01",
                    Version = "v1",
                    StartupId = "s-1",
                    LastPid = 101,
                    LastKnownStatus = BotHealthStatus.Online,
                    CardMessages = [new BotCardBinding { GuildId = 100UL, ChannelId = 200UL, MessageId = 9999UL }],
                },
            ],
        });
        await store.FlushAsync();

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

        for (var i = 2; i <= 6; i++)
        {
            await registry.HandleRegisterAsync(new BotRegisterRequest
            {
                BotId = $"Bot{i:D2}",
                BinName = $"Bot{i:D2}",
                Version = "v1",
                StartupId = $"s-{i}",
                Pid = 100 + i,
                StartedAt = DateTimeOffset.UtcNow,
            });
        }

        var gateway = new FakeDashboardGateway();
        await using var renderer = new DashboardRenderer(
            TestLoggers.Create(),
            configLoader,
            registry,
            metrics,
            dirtyQueue,
            gateway);

        // 1. 首次刷新（6 Bot）：发送 1 系统 + 1 汇总页，同时自动删除遗留旧单卡 9999
        await renderer.RefreshAllAsync();
        Assert.Single(gateway.SentEmbeds);
        Assert.Single(gateway.SentComponents);
        Assert.Contains((200UL, 9999UL), gateway.DeletedMessages);
        var sysBinding = Assert.Single(registry.GetGuildDashboardBindings());
        var page1Id = Assert.Single(sysBinding.BotListMessageIds);
        Assert.True(registry.TryGetSnapshot("Bot01", out var bot1Snap));
        Assert.Empty(bot1Snap.CardMessages);

        // 2. 二次刷新：原地编辑，不新增消息
        await renderer.RefreshAllAsync();
        Assert.Single(gateway.SentEmbeds);
        Assert.Single(gateway.SentComponents);
        Assert.Single(gateway.EditedEmbeds);
        Assert.Single(gateway.EditedComponents);

        // 3. 扩容至 7 Bot：编辑第 1 页并新增第 2 页
        await registry.HandleRegisterAsync(new BotRegisterRequest
        {
            BotId = "Bot07",
            BinName = "Bot07",
            Version = "v1",
            StartupId = "s-7",
            Pid = 107,
            StartedAt = DateTimeOffset.UtcNow,
        });
        await renderer.RefreshAllAsync();
        Assert.Equal(2, gateway.SentComponents.Count);
        var expandedBinding = Assert.Single(registry.GetGuildDashboardBindings());
        Assert.Equal(2, expandedBinding.BotListMessageIds.Count);
        Assert.Equal(page1Id, expandedBinding.BotListMessageIds[0]);
        var page2Id = expandedBinding.BotListMessageIds[1];

        // 4. 缩容回 6 Bot：编辑第 1 页并自动删除多余第 2 页
        Assert.True(await registry.RemoveBotAsync("Bot07"));
        gateway.DeletedMessages.Clear();
        await renderer.RefreshAllAsync();
        var shrunkBinding = Assert.Single(registry.GetGuildDashboardBindings());
        Assert.Equal([page1Id], shrunkBinding.BotListMessageIds);
        Assert.Equal((200UL, page2Id), Assert.Single(gateway.DeletedMessages));

        // 5. 模拟系统面板与第 1 页丢失（404）：自动重建并更新持久化 ID
        gateway.MissingMessageIds.Add(sysBinding.SystemMessageId);
        gateway.MissingMessageIds.Add(page1Id);
        await renderer.RefreshAllAsync();
        Assert.Equal(2, gateway.SentEmbeds.Count);
        Assert.Equal(3, gateway.SentComponents.Count);
        var rebuiltBinding = Assert.Single(registry.GetGuildDashboardBindings());
        Assert.NotEqual(sysBinding.SystemMessageId, rebuiltBinding.SystemMessageId);
        Assert.NotEqual(page1Id, Assert.Single(rebuiltBinding.BotListMessageIds));
    }

    [Fact]
    public async Task DashboardRenderer_ManagesCustomPanels_PreservesAcrossRestartGap_AndDeletesOnBotRemove()
    {
        using var dir = new TempDirectory();
        var configLoader = CreateConfigLoader(dir, guildId: 100UL, dashId: 200UL, alertId: 300UL);
        await using var store = TestRegistryFactory.CreateStore(dir, "PanelDashRegistry");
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

        var reg = await registry.HandleRegisterAsync(new BotRegisterRequest
        {
            BotId = "PgMonitor",
            BinName = "Lunarium.Bot.PgSqlMonitor",
            Version = "v1",
            StartupId = "s-pg",
            Pid = 321,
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

        // 1. 预置重启后的空窗期绑定（Bot 尚未重新推送面板）：不应误删旧面板消息 5555
        await registry.SetPanelMessagesAsync(100UL, 200UL, [new PanelMessageBinding { PanelKey = "PgMonitor::pgsql-primary", MessageId = 5555UL }]);
        await renderer.RefreshAllAsync();
        Assert.Empty(gateway.DeletedMessages);
        var gapBinding = Assert.Single(registry.GetGuildDashboardBindings());
        Assert.Single(gapBinding.PanelMessages);
        Assert.Equal(5555UL, gapBinding.PanelMessages[0].MessageId);

        // 2. 上报面板快照：应原地编辑 5555（不重发新 Embed）
        var ack = await registry.HandlePanelAsync(new PanelReportRequest
        {
            RunId = reg.AllocRunId,
            PanelId = "pgsql-primary",
            Title = "🐘 PostgreSQL 性能与健康监控面板",
            StatusLevel = PanelStatusLevel.Ok,
            Description = "运行正常",
            Fields = [new PanelFieldSpec { Name = "TPS", Value = "88/s", Inline = true }],
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        Assert.True(ack.Accepted);
        await renderer.FlushDirtyAsync();
        Assert.Contains(gateway.EditedEmbeds, e => e.MessageId == 5555UL && e.Embed.Title == "🐘 PostgreSQL 性能与健康监控面板");
        Assert.Single(gateway.SentEmbeds); // 只有宿主机面板是新发的

        // 3. 面板 404 重建
        gateway.MissingMessageIds.Add(5555UL);
        await renderer.RefreshAllAsync();
        var rebuiltPanel = Assert.Single(Assert.Single(registry.GetGuildDashboardBindings()).PanelMessages);
        Assert.NotEqual(5555UL, rebuiltPanel.MessageId);

        // 4. 移除所属 Bot：自动删除对应面板消息并清空绑定
        Assert.True(await registry.RemoveBotAsync("PgMonitor"));
        gateway.DeletedMessages.Clear();
        await renderer.RefreshAllAsync();
        Assert.Contains((200UL, rebuiltPanel.MessageId), gateway.DeletedMessages);
        Assert.Empty(Assert.Single(registry.GetGuildDashboardBindings()).PanelMessages);
    }
}
