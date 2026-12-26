using System.Collections.Concurrent;
using System.Net;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.HealthMonitor.HostMetrics;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Common.Debounce;
using Lunarium.Logging;
using Polly.Retry;

namespace Lunarium.Bot.HealthMonitor.Dashboard;

internal enum DashboardEditOutcome
{
    Succeeded,
    NotFound,
    Failed
}

/// <summary>展示板 Discord REST 网关抽象（便于单测 mock）。</summary>
internal interface IDashboardDiscordGateway
{
    Task<ulong?> SendEmbedAsync(ulong channelId, Embed embed, MessageComponent? components, CancellationToken cancellationToken);
    Task<DashboardEditOutcome> EditEmbedAsync(ulong channelId, ulong messageId, Embed embed, MessageComponent? components, CancellationToken cancellationToken);
    Task<ulong?> SendComponentsAsync(ulong channelId, MessageComponent components, CancellationToken cancellationToken);
    Task<DashboardEditOutcome> EditComponentsAsync(ulong channelId, ulong messageId, MessageComponent components, CancellationToken cancellationToken);
    Task DeleteMessageAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken);
}

internal sealed class DiscordDashboardGateway : IDashboardDiscordGateway, IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _executor;
    private readonly RateLimitedExecutor _patchExecutor;
    private readonly bool _ownsPatchExecutor;
    private readonly AsyncRetryPolicy _retryPolicy;
    private readonly ConcurrentDictionary<ulong, IMessageChannel> _channelCache = new();

    public DiscordDashboardGateway(
        ILogger logger,
        DiscordSocketClient client,
        RateLimitedExecutor executor,
        RateLimitedExecutor? patchExecutor = null)
    {
        _logger = logger.ForContext("DashboardGateway");
        _client = client;
        _executor = executor;
        if (patchExecutor is not null)
        {
            _patchExecutor = patchExecutor;
            _ownsPatchExecutor = false;
        }
        else
        {
            // Discord 同频道 PATCH 共享 5 次 / 5s 桶；专用 0.4 QPS（TokenLimit=1，间隔 2.5s）严格禁突发，任意 5s 窗口最多 2 次 PATCH。
            _patchExecutor = RateLimitedExecutor.CreateSmoothPerRequest(
                concurrency: 1,
                qps: 0.4,
                channelSize: 256,
                onError: ex => _logger.Error(ex, "HealthMonitor 展示板 PATCH 限速器异常"));
            _ownsPatchExecutor = true;
        }

        _retryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    public async Task<ulong?> SendEmbedAsync(
        ulong channelId,
        Embed embed,
        MessageComponent? components,
        CancellationToken cancellationToken)
    {
        try
        {
            var channel = await GetChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return null;
            }

            var message = await _retryPolicy.ExecuteAsync(
                token => _executor.WriteAndWaitAsync(
                    async _ => await channel.SendMessageAsync(
                        embed: embed,
                        components: components,
                        allowedMentions: AllowedMentions.None),
                    token),
                cancellationToken);
            return message.Id;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "发送宿主机展示板失败: ChannelId={ChannelId}", channelId);
            return null;
        }
    }

    public async Task<DashboardEditOutcome> EditEmbedAsync(
        ulong channelId,
        ulong messageId,
        Embed embed,
        MessageComponent? components,
        CancellationToken cancellationToken)
    {
        try
        {
            var channel = await GetChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return DashboardEditOutcome.Failed;
            }

            await _retryPolicy.ExecuteAsync(
                token => _patchExecutor.WriteAndWaitAsync(
                    async _ => await channel.ModifyMessageAsync(
                        messageId,
                        props =>
                        {
                            props.Embed = embed;
                            props.Components = components;
                            props.AllowedMentions = AllowedMentions.None;
                        },
                        options: new RequestOptions { UseSystemClock = false }),
                    token),
                cancellationToken);
            return DashboardEditOutcome.Succeeded;
        }
        catch (HttpException ex) when (IsNotFound(ex))
        {
            return DashboardEditOutcome.NotFound;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "编辑宿主机展示板失败: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
            return DashboardEditOutcome.Failed;
        }
    }

    public async Task<ulong?> SendComponentsAsync(
        ulong channelId,
        MessageComponent components,
        CancellationToken cancellationToken)
    {
        try
        {
            var channel = await GetChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return null;
            }

            var message = await _retryPolicy.ExecuteAsync(
                token => _executor.WriteAndWaitAsync(
                    async _ => await channel.SendMessageAsync(
                        components: components,
                        allowedMentions: AllowedMentions.None),
                    token),
                cancellationToken);
            return message.Id;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "发送 Bot 卡片失败: ChannelId={ChannelId}", channelId);
            return null;
        }
    }

    public async Task<DashboardEditOutcome> EditComponentsAsync(
        ulong channelId,
        ulong messageId,
        MessageComponent components,
        CancellationToken cancellationToken)
    {
        try
        {
            var channel = await GetChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return DashboardEditOutcome.Failed;
            }

            await _retryPolicy.ExecuteAsync(
                token => _patchExecutor.WriteAndWaitAsync(
                    async _ => await channel.ModifyMessageAsync(
                        messageId,
                        props =>
                        {
                            props.Components = components;
                            props.AllowedMentions = AllowedMentions.None;
                        },
                        options: new RequestOptions { UseSystemClock = false }),
                    token),
                cancellationToken);
            return DashboardEditOutcome.Succeeded;
        }
        catch (HttpException ex) when (IsNotFound(ex))
        {
            return DashboardEditOutcome.NotFound;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "编辑 Bot 卡片失败: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
            return DashboardEditOutcome.Failed;
        }
    }

    public async Task DeleteMessageAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken)
    {
        try
        {
            var channel = await GetChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return;
            }

            await _retryPolicy.ExecuteAsync(
                token => _executor.WriteAndWaitAsync(
                    async _ => await channel.DeleteMessageAsync(messageId),
                    token),
                cancellationToken);
        }
        catch (HttpException ex) when (IsNotFound(ex))
        {
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "删除展示板消息失败: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
        }
    }

    private async Task<IMessageChannel?> GetChannelAsync(ulong channelId, CancellationToken cancellationToken)
    {
        if (_channelCache.TryGetValue(channelId, out var cached))
        {
            return cached;
        }

        var channel = await _retryPolicy.ExecuteAsync(
            token => _executor.WriteAndWaitAsync<IChannel?>(
                async _ => await _client.GetChannelAsync(channelId),
                token),
            cancellationToken);

        if (channel is IMessageChannel messageChannel)
        {
            _channelCache[channelId] = messageChannel;
            return messageChannel;
        }

        _logger.Warning("展示板目标频道不存在或不可发消息: ChannelId={ChannelId}", channelId);
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsPatchExecutor)
        {
            await _patchExecutor.DisposeAsync();
        }
    }

    private static bool IsNotFound(HttpException ex) =>
        ex.HttpCode == HttpStatusCode.NotFound || ex.DiscordCode == DiscordErrorCode.UnknownMessage;
}

/// <summary>
/// 展示板渲染与同步控制器：
/// 支持脏标记防抖合并（15s）、兜底周期刷新、多 Container 分页汇总（每页最多 6 Bot）、原地编辑、404 重建与旧单卡自动清理。
/// </summary>
public sealed class DashboardRenderer : IAsyncDisposable
{
    public static readonly TimeSpan DirtyDebounceInterval = TimeSpan.FromSeconds(15);

    private readonly ILogger _logger;
    private readonly ConfigLoader<HealthMonitorConfig> _configLoader;
    private readonly BotRegistryService _registry;
    private readonly HostMetricsService _hostMetrics;
    private readonly DashboardDirtyQueue _dirtyQueue;
    private readonly IDashboardDiscordGateway _gateway;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _lifecycleLock = new();

    private DirtyDebouncer? _debouncer;
    private CancellationTokenSource? _cts;
    private Task? _periodicTask;
    private int _disposed;

    internal DashboardRenderer(
        ILogger logger,
        ConfigLoader<HealthMonitorConfig> configLoader,
        BotRegistryService registry,
        HostMetricsService hostMetrics,
        DashboardDirtyQueue dirtyQueue,
        IDashboardDiscordGateway gateway,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(configLoader);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(hostMetrics);
        ArgumentNullException.ThrowIfNull(dirtyQueue);
        ArgumentNullException.ThrowIfNull(gateway);

        _logger = logger.ForContext("DashboardRenderer");
        _configLoader = configLoader;
        _registry = registry;
        _hostMetrics = hostMetrics;
        _dirtyQueue = dirtyQueue;
        _gateway = gateway;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _periodicTask is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _debouncer = Debouncer.CreateDirty(
                async _ => await FlushDirtyAsync(token),
                DirtyDebounceInterval,
                new DirtyDebouncer.Options
                {
                    OnError = ex => _logger.Warning(ex, "展示板防抖刷新异常"),
                });

            _dirtyQueue.Dirtied += OnDirtied;
            _dirtyQueue.MarkSystemDirty();
            _periodicTask = Task.Run(() => RunPeriodicLoopAsync(token));

            _logger.Info(
                "展示板渲染器已启动（防抖 {Debounce}s，兜底 {Refresh}s）",
                DirtyDebounceInterval.TotalSeconds,
                _configLoader.Value.MonitorOptions.DashboardRefreshSeconds);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? periodicTask;
        DirtyDebouncer? debouncer;

        lock (_lifecycleLock)
        {
            cts = _cts;
            periodicTask = _periodicTask;
            debouncer = _debouncer;
            _cts = null;
            _periodicTask = null;
            _debouncer = null;
        }

        if (cts is null && debouncer is null)
        {
            return;
        }

        _dirtyQueue.Dirtied -= OnDirtied;

        if (cts is not null)
        {
            cts.Cancel();
            if (periodicTask is not null)
            {
                try
                {
                    await periodicTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            cts.Dispose();
        }

        if (debouncer is not null)
        {
            await debouncer.DisposeAsync();
        }

        _logger.Info("展示板渲染器已停止");
    }

    /// <summary>立即全量刷新所有已配置服务器的宿主机面板、附属面板与全部 Bot 汇总页。</summary>
    public async Task RefreshAllAsync(CancellationToken cancellationToken = default)
    {
        _dirtyQueue.Drain();
        await RefreshCoreAsync(refreshSystem: true, refreshPanels: true, refreshBots: true, cancellationToken);
    }

    /// <summary>消费当前脏标记并按需局部刷新。</summary>
    public async Task FlushDirtyAsync(CancellationToken cancellationToken = default)
    {
        var (systemDirty, panelsDirty, dirtyBotIds) = _dirtyQueue.Drain();
        if (!systemDirty && !panelsDirty && dirtyBotIds.Count == 0)
        {
            return;
        }

        await RefreshCoreAsync(systemDirty, panelsDirty, refreshBots: dirtyBotIds.Count > 0, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync();
        _refreshLock.Dispose();
    }

    private void OnDirtied()
    {
        try
        {
            _debouncer?.MarkDirty();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RunPeriodicLoopAsync(CancellationToken cancellationToken)
    {
        // 启动后立即尝试刷新一次，然后按配置间隔兜底刷新。
        try
        {
            await RefreshAllAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "展示板首次刷新失败");
        }

        var interval = TimeSpan.FromSeconds(Math.Max(15, _configLoader.Value.MonitorOptions.DashboardRefreshSeconds));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await RefreshAllAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "展示板周期刷新异常");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshCoreAsync(
        bool refreshSystem,
        bool refreshPanels,
        bool refreshBots,
        CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            if (refreshSystem && refreshPanels && refreshBots)
            {
                // 避免全量周期刷新刚拿锁时，又与同时入队的脏标记产生背靠背重复刷新。
                _dirtyQueue.Drain();
            }

            var guildConfigs = _configLoader.Value.GuildConfigs;
            if (guildConfigs.Count == 0)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            var allBots = _registry.GetAllSnapshots();
            var allPanels = refreshPanels ? _registry.GetAllPanelSnapshots() : [];
            var activeBotIds = new HashSet<string>(allBots.Select(b => b.BotId), StringComparer.Ordinal);
            var systemBindings = _registry.GetGuildDashboardBindings()
                .ToDictionary(b => b.GuildId);

            (Embed Embed, MessageComponent RefreshComponent)? systemPayload = null;
            if (refreshSystem)
            {
                var metrics = _hostMetrics.GetSnapshot();
                systemPayload = DashboardMessageBuilder.BuildSystemDashboard(metrics, allBots, now);
            }

            List<(PanelSnapshot Snapshot, Embed Embed)>? panelPayloads = null;
            if (refreshPanels)
            {
                panelPayloads = allPanels
                    .Select(p => (p, DashboardMessageBuilder.BuildCustomPanel(p)))
                    .ToList();
            }

            IReadOnlyList<MessageComponent>? botPages = null;
            if (refreshBots)
            {
                botPages = DashboardMessageBuilder.BuildBotSummaryPages(allBots, now);
            }

            foreach (var (guildId, guildConfig) in guildConfigs)
            {
                if (guildConfig.DashboardChannelId == 0)
                {
                    continue;
                }

                var channelId = guildConfig.DashboardChannelId;
                systemBindings.TryGetValue(guildId, out var existingBinding);

                if (systemPayload is { } sys)
                {
                    await UpsertSystemMessageAsync(guildId, channelId, existingBinding, sys.Embed, sys.RefreshComponent, cancellationToken);
                }

                if (panelPayloads is not null)
                {
                    await UpsertPanelsAsync(guildId, channelId, existingBinding, panelPayloads, activeBotIds, cancellationToken);
                }

                if (botPages is not null)
                {
                    await UpsertBotPagesAsync(guildId, channelId, existingBinding, botPages, cancellationToken);
                }
            }

            await CleanupLegacyBotCardsAsync(allBots, cancellationToken);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task UpsertPanelsAsync(
        ulong guildId,
        ulong channelId,
        GuildDashboardBinding? existing,
        IReadOnlyList<(PanelSnapshot Snapshot, Embed Embed)> panels,
        IReadOnlySet<string> activeBotIds,
        CancellationToken cancellationToken)
    {
        List<PanelMessageBinding> existingBindings;
        var channelChanged = existing is not null && existing.ChannelId != 0 && existing.ChannelId != channelId;
        if (channelChanged)
        {
            foreach (var old in existing!.PanelMessages)
            {
                if (old.MessageId != 0)
                {
                    await _gateway.DeleteMessageAsync(existing.ChannelId, old.MessageId, cancellationToken);
                }
            }

            existingBindings = [];
        }
        else
        {
            existingBindings = existing?.PanelMessages is { Count: > 0 } items
                ? items.Select(p => new PanelMessageBinding { PanelKey = p.PanelKey, MessageId = p.MessageId }).ToList()
                : [];
        }

        var existingMap = existingBindings.ToDictionary(b => b.PanelKey, b => b.MessageId, StringComparer.Ordinal);
        var updatedBindings = new List<PanelMessageBinding>();
        var currentKeys = new HashSet<string>(StringComparer.Ordinal);
        var botsWithPanels = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (snapshot, embed) in panels)
        {
            currentKeys.Add(snapshot.PanelKey);
            botsWithPanels.Add(snapshot.BotId);

            if (existingMap.TryGetValue(snapshot.PanelKey, out var existingId) && existingId != 0)
            {
                var outcome = await _gateway.EditEmbedAsync(channelId, existingId, embed, components: null, cancellationToken);
                if (outcome != DashboardEditOutcome.NotFound)
                {
                    updatedBindings.Add(new PanelMessageBinding { PanelKey = snapshot.PanelKey, MessageId = existingId });
                    continue;
                }

                _logger.Warning(
                    "附属监控面板消息丢失（404），正在重建: GuildId={GuildId}, ChannelId={ChannelId}, PanelKey={PanelKey}, OldMessageId={MessageId}",
                    guildId, channelId, snapshot.PanelKey, existingId);
            }

            var sentId = await _gateway.SendEmbedAsync(channelId, embed, components: null, cancellationToken);
            if (sentId is > 0)
            {
                updatedBindings.Add(new PanelMessageBinding { PanelKey = snapshot.PanelKey, MessageId = sentId.Value });
            }
        }

        // 防误删：仅在所属 Bot 已不在注册表，或该 Bot 已上报了新面板集合且不再包含该 PanelKey 时才删除旧消息；
        // Monitor 刚重启、Bot 尚未重发面板快照的空窗期保留持久化绑定，确保面板顺序固定在宿主机面板与 Bot 汇总卡之间。
        foreach (var old in existingBindings)
        {
            if (currentKeys.Contains(old.PanelKey))
            {
                continue;
            }

            var ownerBotId = ExtractBotIdFromPanelKey(old.PanelKey);
            var ownerRemoved = ownerBotId is not null && !activeBotIds.Contains(ownerBotId);
            var ownerReplacedPanels = ownerBotId is not null && botsWithPanels.Contains(ownerBotId);

            if (ownerRemoved || ownerReplacedPanels)
            {
                if (old.MessageId != 0)
                {
                    await _gateway.DeleteMessageAsync(channelId, old.MessageId, cancellationToken);
                }
            }
            else
            {
                updatedBindings.Add(old);
            }
        }

        var changed = channelChanged
            || existingBindings.Count != updatedBindings.Count
            || !existingBindings.OrderBy(b => b.PanelKey, StringComparer.Ordinal)
                .SequenceEqual(
                    updatedBindings.OrderBy(b => b.PanelKey, StringComparer.Ordinal),
                    PanelMessageBindingComparer.Instance);

        if (changed)
        {
            await _registry.SetPanelMessagesAsync(guildId, channelId, updatedBindings);
        }
    }

    private static string? ExtractBotIdFromPanelKey(string panelKey)
    {
        var idx = panelKey.IndexOf("::", StringComparison.Ordinal);
        return idx > 0 ? panelKey[..idx] : null;
    }

    private sealed class PanelMessageBindingComparer : IEqualityComparer<PanelMessageBinding>
    {
        public static readonly PanelMessageBindingComparer Instance = new();

        public bool Equals(PanelMessageBinding? x, PanelMessageBinding? y) =>
            x is not null && y is not null
            && string.Equals(x.PanelKey, y.PanelKey, StringComparison.Ordinal)
            && x.MessageId == y.MessageId;

        public int GetHashCode(PanelMessageBinding obj) =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(obj.PanelKey), obj.MessageId);
    }

    private async Task UpsertSystemMessageAsync(
        ulong guildId,
        ulong channelId,
        GuildDashboardBinding? existing,
        Embed embed,
        MessageComponent components,
        CancellationToken cancellationToken)
    {
        if (existing is not null && existing.ChannelId == channelId && existing.SystemMessageId != 0)
        {
            var outcome = await _gateway.EditEmbedAsync(channelId, existing.SystemMessageId, embed, components, cancellationToken);
            if (outcome != DashboardEditOutcome.NotFound)
            {
                return;
            }

            _logger.Warning("宿主机展示板消息丢失（404），正在重建: GuildId={GuildId}, ChannelId={ChannelId}, OldMessageId={MessageId}",
                guildId, channelId, existing.SystemMessageId);
        }

        var sentId = await _gateway.SendEmbedAsync(channelId, embed, components, cancellationToken);
        if (sentId is > 0)
        {
            await _registry.SetSystemMessageIdAsync(guildId, channelId, sentId.Value);
        }
    }

    private async Task UpsertBotPagesAsync(
        ulong guildId,
        ulong channelId,
        GuildDashboardBinding? existing,
        IReadOnlyList<MessageComponent> pages,
        CancellationToken cancellationToken)
    {
        List<ulong> existingIds;
        var channelChanged = existing is not null && existing.ChannelId != 0 && existing.ChannelId != channelId;
        if (channelChanged)
        {
            foreach (var oldId in existing!.BotListMessageIds)
            {
                if (oldId != 0)
                {
                    await _gateway.DeleteMessageAsync(existing.ChannelId, oldId, cancellationToken);
                }
            }

            existingIds = [];
        }
        else
        {
            existingIds = existing?.BotListMessageIds is { Count: > 0 } ids
                ? [.. ids]
                : [];
        }

        var updatedIds = new List<ulong>(pages.Count);

        for (var i = 0; i < pages.Count; i++)
        {
            var pageComponent = pages[i];
            var existingId = i < existingIds.Count ? existingIds[i] : 0UL;

            if (existingId != 0)
            {
                var outcome = await _gateway.EditComponentsAsync(channelId, existingId, pageComponent, cancellationToken);
                if (outcome != DashboardEditOutcome.NotFound)
                {
                    // Failed 时保留原 ID，避免网络抖动造成重复消息。
                    updatedIds.Add(existingId);
                    continue;
                }

                _logger.Warning(
                    "Bot 汇总页消息丢失（404），正在重建: GuildId={GuildId}, ChannelId={ChannelId}, Page={Page}, OldMessageId={MessageId}",
                    guildId, channelId, i + 1, existingId);
            }

            var sentId = await _gateway.SendComponentsAsync(channelId, pageComponent, cancellationToken);
            if (sentId is > 0)
            {
                updatedIds.Add(sentId.Value);
            }
        }

        if (existingIds.Count > pages.Count)
        {
            for (var i = pages.Count; i < existingIds.Count; i++)
            {
                if (existingIds[i] != 0)
                {
                    await _gateway.DeleteMessageAsync(channelId, existingIds[i], cancellationToken);
                }
            }
        }

        var bindingChanged = channelChanged || !existingIds.SequenceEqual(updatedIds);
        if (bindingChanged)
        {
            await _registry.SetBotListMessageIdsAsync(guildId, channelId, updatedIds);
        }
    }

    private async Task CleanupLegacyBotCardsAsync(
        IReadOnlyList<BotRuntimeSnapshot> allBots,
        CancellationToken cancellationToken)
    {
        var legacyBindings = allBots
            .SelectMany(b => b.CardMessages)
            .Where(c => c.ChannelId != 0 && c.MessageId != 0)
            .DistinctBy(c => (c.ChannelId, c.MessageId))
            .ToList();

        if (legacyBindings.Count == 0)
        {
            return;
        }

        _logger.Info("检测到 {Count} 条旧版独立 Bot 卡片绑定，正在自动清理...", legacyBindings.Count);
        foreach (var binding in legacyBindings)
        {
            await _gateway.DeleteMessageAsync(binding.ChannelId, binding.MessageId, cancellationToken);
        }

        await _registry.ClearLegacyBotCardBindingsAsync();
    }
}
