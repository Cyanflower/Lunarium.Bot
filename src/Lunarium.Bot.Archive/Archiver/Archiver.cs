using System.Net;

using Discord;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;

using Lunarium.Bot.Archive.Health;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Archive.Notifier;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.OpenAPI;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

using Polly.Retry;

namespace Lunarium.Bot.Archive.Archiver;

/// <summary>
/// 一轮归档的编排：抓取活跃线程 → 白名单分类 → 置顶扫描 → 按活跃度归档 → 状态报告。
/// </summary>
public sealed class Archiver
{
    /// <summary>单轮优先归档批处理上限；超出部分顺延到下一轮继续。</summary>
    private const int MaxPriorityArchivePerRound = 100;

    private readonly ILogger _logger;
    private readonly ConfigLoader<ArchiveConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly NotifierManager _notifier;
    private readonly PinnedMonitoring _pinnedMonitoring;
    private readonly PriorityArchiveService _priorityArchive;
    private readonly ArchiveOperationService _operationService;
    private readonly IArchiveHealthReporter _healthReporter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;

    internal Archiver(
        ILogger logger,
        ConfigLoader<ArchiveConfig> configLoader,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        NotifierManager notifier,
        PinnedMonitoring pinnedMonitoring,
        PriorityArchiveService priorityArchive,
        ArchiveOperationService operationService,
        IArchiveHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("Archiver");
        _configLoader = configLoader;
        _client = client;
        _rateLimitedExecutor = rateLimitedExecutor;
        _notifier = notifier;
        _pinnedMonitoring = pinnedMonitoring;
        _priorityArchive = priorityArchive;
        _operationService = operationService;
        _healthReporter = healthReporter ?? NullArchiveHealthReporter.Instance;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    public async Task<ArchiveRunSummary> Archive(CancellationToken cancellationToken)
    {
        _logger.Info("====== 定时归档任务开始 ======");

        try
        {
            return await ProcessAllGuildsArchiveTask(cancellationToken);
        }
        finally
        {
            _logger.Info("====== 定时归档任务结束 ======");
        }
    }

    private async Task<ArchiveRunSummary> ProcessAllGuildsArchiveTask(CancellationToken cancellationToken)
    {
        var guildConfigs = _configLoader.Value.GuildConfigs;
        var configuredCount = guildConfigs.Count;
        var processedCount = 0;
        var missingCount = 0;
        var failedCount = 0;
        var totalActiveThreads = 0;
        var archivedSucceeded = 0;
        var archivedFailed = 0;
        var priorityArchivedCount = 0;
        var pinnedChangeCount = 0;
        var expiredUnlockedCount = 0;
        var guildErrors = new List<string>();

        foreach ((ulong guildId, GuildConfig? guildConfig) in guildConfigs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            DateTimeOffset taskStartTime = DateTimeOffset.UtcNow;
            SocketGuild? guild = _client.GetGuild(guildId);
            if (guild is null)
            {
                missingCount++;
                _logger.Warning("处理服务器 {GuildId} 时未能获取到 SocketGuild 对象，该服务器跳过处理", guildId);
                _healthReporter.ReportIncident(
                    "Archive",
                    IncidentSeverity.Warning,
                    $"配置服务器不在 Bot 缓存中: {guildId}",
                    "未能获取到 SocketGuild，本轮已跳过",
                    $"guild-missing:{guildId}");
                continue;
            }

            _healthReporter.ResolveIncidentIfActive(
                "Archive",
                $"guild-missing:{guildId}",
                $"配置服务器已恢复可见: {guild.Name}");

            var context = new GuildContext(
                guild,
                guildConfig,
                guildConfig.PinnedMonitoringChannelIds.ToHashSet());

            _logger.Info("开始处理服务器 {GuildName}({GuildId}) (活跃线程上限: {Limit})",
                guild.Name, guildId, guildConfig.ArchiveLimit);

            try
            {
                var stats = await ProcessSingleGuildArchive(context, taskStartTime, cancellationToken);
                processedCount++;
                totalActiveThreads += stats.ActiveThreads;
                archivedSucceeded += stats.ArchivedSucceeded;
                archivedFailed += stats.ArchivedFailed;
                priorityArchivedCount += stats.PriorityArchived;
                pinnedChangeCount += stats.PinnedChanges;
                expiredUnlockedCount += stats.ExpiredUnlocked;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedCount++;
                guildErrors.Add($"{guild.Name}({guildId}): {ex.GetType().Name}: {ex.Message}");
                _logger.Error(ex, "处理服务器 {GuildName}({GuildId}) 的归档任务时发生异常", guild.Name, guildId);
            }

            _logger.Info("服务器 {GuildName}({GuildId}) 处理完成，总耗时: {Duration:F2} 秒",
                guild.Name, guildId, (DateTimeOffset.UtcNow - taskStartTime).TotalSeconds);
        }

        return new ArchiveRunSummary(
            ConfiguredGuildCount: configuredCount,
            ProcessedGuildCount: processedCount,
            MissingGuildCount: missingCount,
            FailedGuildCount: failedCount,
            TotalActiveThreads: totalActiveThreads,
            ArchivedSucceeded: archivedSucceeded,
            ArchivedFailed: archivedFailed,
            PriorityArchivedCount: priorityArchivedCount,
            PinnedChangeCount: pinnedChangeCount,
            ExpiredUnlockedCount: expiredUnlockedCount,
            GuildErrors: guildErrors);
    }

    private sealed record SingleGuildArchiveStats(
        int ActiveThreads,
        int ArchivedSucceeded,
        int ArchivedFailed,
        int PriorityArchived,
        int PinnedChanges,
        int ExpiredUnlocked);

    private async Task<SingleGuildArchiveStats> ProcessSingleGuildArchive(
        GuildContext context,
        DateTimeOffset taskStartTime,
        CancellationToken cancellationToken)
    {
        // 1. 获取服务器所有活跃线程
        ActiveThreads? active = await GetEligibleChannelsFromGuild(context, cancellationToken);
        _logger.Info("[{GuildName}({GuildId})] 步骤1/6: 获取到 {ThreadCount} 个活跃线程",
            context.Guild.Name, context.Guild.Id, active.Items.Count);

        // 2. 取本服有效的优先归档映射，并按白名单分类：Pinned / Priority / Normal 三个互斥桶
        IReadOnlyDictionary<ulong, PriorityArchiveEntry>? priorityMap = _priorityArchive.GetActiveMapAndPrune(context.Guild.Id, DateTimeOffset.UtcNow);
        ClassifiedThreads? classified = ClassifyThreadsByPinnedStatus(context, active, priorityMap);
        _logger.Info("[{GuildName}({GuildId})] 步骤2/6: 分类完成 -> {PinnedCount} 个监控置顶帖, {PriorityCount} 个优先归档帖, {NormalCount} 个普通线程, {SkippedCount} 个置顶优先冲突已跳过",
            context.Guild.Name, context.Guild.Id,
            classified.Pinned.Count, classified.Priority.Count, classified.Normal.Count,
            classified.SkippedPinnedPriorityCount);

        // 3. 每轮都做置顶扫描；即使本轮不需要归档也要执行
        PinnedReconcileResult? reconcileResult = await _pinnedMonitoring.ReconcileAsync(
            context.Guild.Id,
            context.PinnedChannels,
            classified.Pinned.Select(x => x.Thread).ToList(),
            cancellationToken);

        if (reconcileResult.Failed)
        {
            _logger.Warning("[{GuildName}({GuildId})] 步骤3/6: 置顶扫描失败，本轮跳过置顶变更通知",
                context.Guild.Name, context.Guild.Id);
        }
        else
        {
            _logger.Info("[{GuildName}({GuildId})] 步骤3/6: 置顶扫描完成 -> 新增 {NewCount} 个, 丢失 {LostCount} 个, 变更 {UpdatedCount} 个, 未变动 {UnchangedCount} 个",
                context.Guild.Name, context.Guild.Id,
                reconcileResult.NewCount, reconcileResult.LostCount, reconcileResult.UpdatedCount, reconcileResult.UnchangedCount);

            await _pinnedMonitoring.NotifyChangesAsync(context.Guild.Id, reconcileResult, cancellationToken);
        }

        // 3.5 处理到期的临时锁帖：内部完整兜底，失败不影响后续归档步骤。
        var unlockedCount = await _operationService.ProcessExpiredLocksAsync(context.Guild.Id, cancellationToken);
        _logger.Info("[{GuildName}({GuildId})] 步骤3.5/6: 到期锁帖巡检完成 (自动解锁 {UnlockedCount} 个)",
            context.Guild.Name, context.Guild.Id, unlockedCount);

        // 4. 置顶帖与归档彻底分流：置顶帖不进归档候选，只用来扣减普通线程的可用额度。
        //    可用额度 = 上限 - 置顶帖数（置顶帖本就占着 limit 里的名额），
        //    余量 = 1000 - limit 由 Discord 的活跃线程上限兜底。
        //    优先归档无条件执行，但其数量先从普通超限里扣掉（不占用普通排序名额）。
        // 4a. 优先归档：先排除因本轮/历史置顶告警受保护的帖子，再按 AddedAt 升序（其次 ThreadId）截取单轮上限，剩余顺延到下一轮
        int pendingAlertSkippedCount = 0;
        List<PriorityActiveThread>? eligiblePriority = new List<PriorityActiveThread>(classified.Priority.Count);
        foreach (PriorityActiveThread candidate in classified.Priority)
        {
            if (_pinnedMonitoring.HasPendingAlertForThread(context.Guild.Id, candidate.Snapshot.Thread.Id))
            {
                pendingAlertSkippedCount++;
                _logger.Warning("[{GuildName}({GuildId})] 步骤4/6: 线程 {ThreadId} 存在待处理的置顶监控告警，置顶保护优先，本轮跳过优先归档",
                    context.Guild.Name, context.Guild.Id, candidate.Snapshot.Thread.Id);
                continue;
            }

            eligiblePriority.Add(candidate);
        }

        int skippedPinnedPriorityCount = classified.SkippedPinnedPriorityCount + pendingAlertSkippedCount;

        // 优先归档无条件执行，实际进入本轮/待执行池的优先帖数量先从普通超限里扣掉
        int regularBudget = Math.Max(0, context.ActiveLimit - classified.Pinned.Count);
        int excessCount = Math.Max(0, classified.RegularCount - regularBudget);
        int normalNeeded = Math.Max(0, excessCount - eligiblePriority.Count);
        int safetyLimit = (int)((ArchiveConfigLimits.LimitExclusiveMax - ArchiveConfigLimits.LimitInclusiveMin) * 1.2);

        var selectedPriority = eligiblePriority
            .OrderBy(item => item.Entry.AddedAt)
            .ThenBy(item => item.Snapshot.Thread.Id)
            .Take(MaxPriorityArchivePerRound)
            .ToList();
        int deferredPriorityCount = Math.Max(0, eligiblePriority.Count - selectedPriority.Count);
        int totalPlannedCount = selectedPriority.Count + normalNeeded;

        // 4b. 只有普通自动筛选受安全围栏约束；优先归档不受围栏拦截
        var selectedNormal = new List<TimedThread>();
        bool normalSafetyLimitTriggered = false;
        int unreadable = 0;

        if (normalNeeded > 0)
        {
            if (normalNeeded > safetyLimit)
            {
                normalSafetyLimitTriggered = true;
                _logger.Error("[{GuildName}({GuildId})] 步骤4/6: 普通线程本轮需要归档 {Needed} 个，超过安全围栏 {Safety}，已跳过普通自动归档（优先归档照常执行）",
                    context.Guild.Name, context.Guild.Id, normalNeeded, safetyLimit);
            }
            else
            {
                // 仅在普通部分确实需要归档时逐帖取最后活跃时间（不需要归档的周期不产生任何额外请求）
                _logger.Info("[{GuildName}({GuildId})] 步骤4/6: 普通线程 {RegularCount} 超过可用额度 {Budget}（上限 {Limit} - 置顶 {Pinned}），需归档 {Needed} 个，开始获取最后活跃时间",
                    context.Guild.Name, context.Guild.Id,
                    classified.RegularCount, regularBudget, context.ActiveLimit, classified.Pinned.Count, normalNeeded);

                var timed = await GetThreadsWithLastActivityTime(context, classified.Normal, cancellationToken);

                unreadable = timed.Count(thread => thread.Unreadable);
                if (unreadable > 0)
                {
                    _logger.Warning("[{GuildName}({GuildId})] 步骤4/6: {Count} 个线程拿不到最后活跃时间，本轮按最活跃处理（不会被归档）",
                        context.Guild.Name, context.Guild.Id, unreadable);
                }

                selectedNormal = timed
                    .OrderByDescending(thread => thread.LastMessageAt)
                    .ThenByDescending(thread => thread.Thread.Id)
                    .TakeLast(Math.Min(normalNeeded, timed.Count))
                    .ToList();
            }
        }
        else
        {
            _logger.Info("[{GuildName}({GuildId})] 步骤4/6: 普通线程 {RegularCount} 未超过可用额度 {Budget}（上限 {Limit} - 置顶 {Pinned}），跳过最后活跃时间获取",
                context.Guild.Name, context.Guild.Id,
                classified.RegularCount, regularBudget, context.ActiveLimit, classified.Pinned.Count);
        }

        ArchiveOutcome outcome;

        if (selectedPriority.Count > 0 || selectedNormal.Count > 0)
        {
            // 5. 优先归档项排在最前，然后是普通项
            _logger.Info("[{GuildName}({GuildId})] 步骤5/6: 开始归档 {Priority} 个优先帖 + {Normal} 个普通线程（顺延优先帖 {Deferred} 个）",
                context.Guild.Name, context.Guild.Id,
                selectedPriority.Count, selectedNormal.Count, deferredPriorityCount);

            outcome = await ArchiveSelectedThreads(
                context,
                selectedPriority,
                selectedNormal,
                active.Items.Count,
                classified.Pinned.Count,
                totalPlannedCount,
                unreadable,
                excessCount > 0,
                deferredPriorityCount,
                skippedPinnedPriorityCount,
                normalSafetyLimitTriggered,
                cancellationToken);

            _logger.Info("[{GuildName}({GuildId})] 步骤5/6: 归档执行完成，共处理 {Count} 个线程",
                context.Guild.Name, context.Guild.Id, outcome.Items.Count);
        }
        else
        {
            outcome = new ArchiveOutcome(
                TotalActiveThreads: active.Items.Count,
                PinnedCount: classified.Pinned.Count,
                Items: Array.Empty<ArchiveItemResult>(),
                HasExcessThreads: excessCount > 0,
                PlannedCount: totalPlannedCount,
                UnreadableCount: unreadable,
                PriorityCount: 0,
                DeferredPriorityCount: deferredPriorityCount,
                SkippedPinnedPriorityCount: skippedPinnedPriorityCount,
                NormalSafetyLimitTriggered: normalSafetyLimitTriggered);

            _logger.Info("[{GuildName}({GuildId})] 步骤5/6: 无优先或普通归档候选，跳过归档",
                context.Guild.Name, context.Guild.Id);
        }

        // 6. 状态报告
        _logger.Info("[{GuildName}({GuildId})] 步骤6/6: 更新归档状态报告",
            context.Guild.Name, context.Guild.Id);

        await _notifier.UpdateArchiveStatusReportAsync(
            context,
            outcome,
            DateTimeOffset.UtcNow - taskStartTime,
            cancellationToken);

        // 7. 运维健康事件与自动恢复闭环
        var guildId = context.Guild.Id;
        if (outcome.NormalSafetyLimitTriggered)
        {
            _healthReporter.ReportIncident(
                "Archive",
                IncidentSeverity.Error,
                $"服务器 {context.Guild.Name} 触发归档安全围栏",
                $"本轮普通归档候选超过安全围栏，已跳过普通自动归档（优先归档照常执行）",
                $"safety-limit:{guildId}");
        }
        else
        {
            _healthReporter.ResolveIncidentIfActive(
                "Archive",
                $"safety-limit:{guildId}",
                $"服务器 {context.Guild.Name} 归档安全围栏已解除");
        }

        var forbiddenCount = outcome.Items.Count(item =>
            !item.Success && item.Error is HttpException httpEx && httpEx.HttpCode == HttpStatusCode.Forbidden);
        var nonForbiddenFailCount = outcome.Items.Count(item =>
            !item.Success && !(item.Error is HttpException httpEx && httpEx.HttpCode == HttpStatusCode.Forbidden));

        if (forbiddenCount > 0)
        {
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Error,
                $"服务器 {context.Guild.Name} 归档被拒绝 (403)",
                $"本轮共 {forbiddenCount} 个帖子归档返回 403，请检查「管理线程 / 管理帖子」权限",
                $"perm-403:{guildId}");
        }
        else if (outcome.Items.Count > 0)
        {
            _healthReporter.ResolveIncidentIfActive(
                "Discord",
                $"perm-403:{guildId}",
                $"服务器 {context.Guild.Name} 管理线程权限已恢复");
        }

        if (nonForbiddenFailCount > 0)
        {
            _healthReporter.ReportIncident(
                "Archive",
                IncidentSeverity.Warning,
                $"服务器 {context.Guild.Name} 本轮归档存在失败项",
                $"本轮共有 {nonForbiddenFailCount} 个帖子归档失败（非 403）",
                $"archive-partial-fail:{guildId}");
        }
        else
        {
            _healthReporter.ResolveIncidentIfActive(
                "Archive",
                $"archive-partial-fail:{guildId}",
                $"服务器 {context.Guild.Name} 归档已恢复正常（无失败项）");
        }

        var succeededCount = outcome.Items.Count(item => item.Success);
        var failedItemCount = outcome.Items.Count - succeededCount;
        var priorityArchived = outcome.Items.Count(item => item.Success && item.Priority is not null);
        var pinnedChanges = reconcileResult.Failed
            ? 0
            : reconcileResult.NewCount + reconcileResult.LostCount + reconcileResult.UpdatedCount;

        return new SingleGuildArchiveStats(
            ActiveThreads: active.Items.Count,
            ArchivedSucceeded: succeededCount,
            ArchivedFailed: failedItemCount,
            PriorityArchived: priorityArchived,
            PinnedChanges: pinnedChanges,
            ExpiredUnlocked: unlockedCount);
    }

    private async Task<ActiveThreads> GetEligibleChannelsFromGuild(
        GuildContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var threads = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync<List<ActiveThreadSnapshot>>(
                    async _ =>
                    {
                        var all = await _client.GetActiveThreadSnapshotsAsync(context.Guild);
                        return [.. all];
                    },
                    token),
                cancellationToken);

            return new ActiveThreads(threads);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[{GuildName}({GuildId})] 步骤1/6: 获取服务器活跃线程失败",
                context.Guild.Name, context.Guild.Id);
            throw;
        }
    }

    private ClassifiedThreads ClassifyThreadsByPinnedStatus(
        GuildContext context,
        ActiveThreads activeThreads,
        IReadOnlyDictionary<ulong, PriorityArchiveEntry> priorityMap)
    {
        try
        {
            var pinnedThreads = new List<ActiveThreadSnapshot>();
            var priorityThreads = new List<PriorityActiveThread>();
            var normalThreads = new List<ActiveThreadSnapshot>();
            var skippedPinnedPriorityCount = 0;

            foreach (var thread in activeThreads.Items)
            {
                // 空列表 = 监控全部父频道（与 GuildConfig.PinnedMonitoringChannelIds 的语义一致）
                var isMonitored = context.PinnedChannels.Count is 0
                                  || context.PinnedChannels.Contains(thread.Thread.ParentChannelId);

                // 1) 置顶保护始终高于优先归档：监控频道的置顶帖直接分流到 Pinned
                if (isMonitored && thread.Thread.Flags.HasFlag(ChannelFlags.Pinned))
                {
                    if (priorityMap.ContainsKey(thread.Thread.Id))
                    {
                        skippedPinnedPriorityCount++;
                        _logger.Warning("[{GuildName}({GuildId})] 步骤2/6: 监控置顶帖 {ThreadId} 命中优先归档，置顶保护优先，本轮跳过优先归档",
                            context.Guild.Name, context.Guild.Id, thread.Thread.Id);
                    }

                    pinnedThreads.Add(thread);
                    continue;
                }

                // 2) 命中优先表：非监控频道但带置顶标记时跳过优先归档，条目保留
                if (priorityMap.TryGetValue(thread.Thread.Id, out var entry))
                {
                    if (thread.Thread.Flags.HasFlag(ChannelFlags.Pinned))
                    {
                        skippedPinnedPriorityCount++;
                        _logger.Warning("[{GuildName}({GuildId})] 步骤2/6: 线程 {ThreadId} 命中优先归档但仍带置顶标记，置顶保护优先，本轮跳过优先归档",
                            context.Guild.Name, context.Guild.Id, thread.Thread.Id);
                        normalThreads.Add(thread);
                    }
                    else
                    {
                        priorityThreads.Add(new PriorityActiveThread(thread, entry));
                    }

                    continue;
                }

                normalThreads.Add(thread);
            }

            return new ClassifiedThreads(
                pinnedThreads,
                priorityThreads,
                normalThreads,
                skippedPinnedPriorityCount);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[{GuildName}({GuildId})] 步骤2/6: 对服务器活跃线程分类失败",
                context.Guild.Name, context.Guild.Id);
            throw;
        }
    }

    private async Task<IReadOnlyList<TimedThread>> GetThreadsWithLastActivityTime(
        GuildContext context,
        IReadOnlyList<ActiveThreadSnapshot> regularThreads,
        CancellationToken cancellationToken)
    {
        var restReq = regularThreads.Where(x => x.LastMessageAt is null).ToList();

        List<TimedThread> result = new();
        if (restReq.Count > 0)
        {
            // var count = 0;
            var tasks = restReq.Select(async threadSnap =>
            {
                // var current = Interlocked.Increment(ref count);
                try
                {
                    // _logger.Debug("[{GuildName}({GuildId})] 步骤4/6: 获取第 {Current}/{Total} 个普通线程的最后活跃时间",
                    //     context.Guild.Name, context.Guild.Id, current, regularThreads.Count);

                    var lastMessageTime = await _httpRetryPolicy.ExecuteAsync(
                        token => _rateLimitedExecutor.WriteAndWaitAsync<DateTimeOffset?>(
                            async _ =>
                            {
                                var recentMessages = await threadSnap.Thread.GetMessagesAsync(1).FlattenAsync();
                                var lastMessage = recentMessages.FirstOrDefault();
                                // 读不到最后消息时返回 null：由调用侧按“最活跃”处理，本轮不参与归档
                                return lastMessage?.CreatedAt;
                            },
                            token),
                        cancellationToken);

                    return lastMessageTime is { } lastActivity
                        ? new TimedThread(threadSnap.Thread, lastActivity)
                        : new TimedThread(threadSnap.Thread, DateTimeOffset.MaxValue, Unreadable: true);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "[{GuildName}({GuildId})] 步骤4/6: 获取线程 {ThreadId} 最后消息时间失败",
                        context.Guild.Name, context.Guild.Id, threadSnap.Thread.Id);
                    return new TimedThread(threadSnap.Thread, DateTimeOffset.MaxValue, Unreadable: true);
                }
            });
            result.AddRange(await Task.WhenAll(tasks));
        }
        
        foreach (var threadSnap in regularThreads)
        {
            if (threadSnap.LastMessageAt is { } lastMessageAt)
            {
                result.Add(new(threadSnap.Thread, lastMessageAt));
            }
        }

        return result;
    }

    /// <summary>
    /// 执行本轮选中的优先归档项与普通归档项。优先项排在最前：
    /// 发 REST 前会再次确认条目仍在优先表且未过期，期间被移除/过期则跳过。
    /// </summary>
    private async Task<ArchiveOutcome> ArchiveSelectedThreads(
        GuildContext context,
        IReadOnlyList<PriorityActiveThread> priorityThreads,
        IReadOnlyList<TimedThread> normalThreads,
        int totalActiveThreads,
        int pinnedCount,
        int plannedCount,
        int unreadableCount,
        bool hasExcessThreads,
        int deferredPriorityCount,
        int skippedPinnedPriorityCount,
        bool normalSafetyLimitTriggered,
        CancellationToken cancellationToken)
    {
        var priorityTasks = priorityThreads.Select(async candidate =>
        {
            var thread = candidate.Snapshot.Thread;

            // 选中到执行之间可能被 /优先归档 移除或刚好到期：发 REST 前再确认一次
            if (!_priorityArchive.IsStillActive(context.Guild.Id, thread.Id, DateTimeOffset.UtcNow))
            {
                _logger.Info("[{GuildName}({GuildId})] 步骤5/6: 优先归档线程 {ThreadId} 在执行前已被移除或过期，跳过",
                    context.Guild.Name, context.Guild.Id, thread.Id);
                return (ArchiveItemResult?)null;
            }

            return (ArchiveItemResult?)await ArchiveThreadAsync(
                context,
                thread,
                candidate.Snapshot.LastMessageAt,
                candidate.Entry,
                cancellationToken);
        });

        var priorityResults = (await Task.WhenAll(priorityTasks))
            .Where(result => result is not null)
            .Select(result => result!)
            .ToList();

        var normalTasks = normalThreads.Select(thread =>
            ArchiveThreadAsync(context, thread.Thread, thread.LastMessageAt, null, cancellationToken));

        var normalResults = await Task.WhenAll(normalTasks);

        // 优先项排在最前，然后才是普通项
        var results = priorityResults.Concat(normalResults).ToList();

        var successful = results.Count(result => result.Success);
        var prioritySuccessful = priorityResults.Count(result => result.Success);

        _logger.Info("[{GuildName}({GuildId})] 步骤5/6: 归档结果 -> 优先 {Priority} 个（成功 {PrioritySuccess}），普通 {Normal} 个，成功 {Success}，失败 {Failed}",
            context.Guild.Name, context.Guild.Id,
            priorityResults.Count, prioritySuccessful, normalResults.Length,
            successful, results.Count - successful);

        return new ArchiveOutcome(
            TotalActiveThreads: totalActiveThreads,
            PinnedCount: pinnedCount,
            Items: results,
            HasExcessThreads: hasExcessThreads,
            PlannedCount: plannedCount,
            UnreadableCount: unreadableCount,
            PriorityCount: priorityResults.Count,
            DeferredPriorityCount: deferredPriorityCount,
            SkippedPinnedPriorityCount: skippedPinnedPriorityCount,
            NormalSafetyLimitTriggered: normalSafetyLimitTriggered);
    }

    private async Task<ArchiveItemResult> ArchiveThreadAsync(
        GuildContext context,
        RestThreadChannel thread,
        DateTimeOffset? lastActiveAt,
        PriorityArchiveEntry? priority,
        CancellationToken cancellationToken)
    {
        var kind = priority is null ? "归档" : "优先归档";

        try
        {
            await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync(
                    async _ =>
                    {
                        await thread.ModifyAsync(properties =>
                        {
                            properties.Archived = true;
                        });
                    },
                    token),
                cancellationToken);

            _logger.Info("[{GuildName}({GuildId})] 步骤5/6: -> 成功{Kind}线程 {ThreadId} (最后活跃于: {LastActiveAt})",
                context.Guild.Name, context.Guild.Id, kind, thread.Id,
                lastActiveAt is { } value ? value.ToString("O") : "未知");

            return new ArchiveItemResult(thread, lastActiveAt, true, null, priority);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.Error(ex, "[{GuildName}({GuildId})] 步骤5/6: {Kind}线程 {ThreadId} 被拒绝(403)，Bot 可能缺少「管理线程 / 管理帖子」权限",
                context.Guild.Name, context.Guild.Id, kind, thread.Id);
            return new ArchiveItemResult(thread, lastActiveAt, false, ex, priority);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[{GuildName}({GuildId})] 步骤5/6: {Kind}线程 {ThreadId} 时发生异常",
                context.Guild.Name, context.Guild.Id, kind, thread.Id);
            return new ArchiveItemResult(thread, lastActiveAt, false, ex, priority);
        }
    }
}
