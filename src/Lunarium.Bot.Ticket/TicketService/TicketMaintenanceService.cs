using System.Net;

using Discord;
using Discord.Net;
using Discord.WebSocket;

using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Proto.Health;
using Lunarium.Bot.Ticket.Health;
using Lunarium.Bot.Ticket.Model;
using Lunarium.Logging;

using Microsoft.Extensions.Hosting;

namespace Lunarium.Bot.Ticket.TicketService;

/// <summary>
/// 工单后台维护：
/// <list type="number">
///   <item>启动对账：已通过/已关闭但缺频道坐标的工单，按频道名认领；待审核但缺审核卡片的工单重发卡片。</item>
///   <item>定时巡检（默认 5 分钟）：自动通过到点工单（复用 <see cref="TicketWorkflowService.ApproveAsync"/>）并发送长时间无回复安抚（复用 <see cref="TicketSootheService"/>）。</item>
///   <item>高频检查（默认 10 秒）：执行到期的归档频道删除（仅在存在到期项时按需向健康监控上报 Job）。</item>
/// </list>
/// <para>
/// 本服务不在宿主 DI 里，由 <c>TicketBotService</c> 在首次就绪后手动 <c>StartAsync</c>，
/// 否则拿不到私有容器里的服务。
/// </para>
/// </summary>
public sealed class TicketMaintenanceService : BackgroundService
{
    public const string ReconcileJobId = "ticket-reconcile";
    public const string ReconcileDisplayName = "启动工单对账";
    public const string MaintenanceJobId = "ticket-maintenance";
    public const string MaintenanceDisplayName = "自动审批与安抚巡检";
    public const string ChannelDeleteJobId = "ticket-channel-delete";
    public const string ChannelDeleteDisplayName = "归档频道到期删除";

    /// <summary>删除队列检查周期（需要秒级精度）。</summary>
    public static readonly TimeSpan DeletionScanInterval = TimeSpan.FromSeconds(10);

    /// <summary>自动通过与自动安抚巡检周期（配置单位分别为小时与 ≥5 分钟）。</summary>
    public static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan ReconcileTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan JobGracePeriod = TimeSpan.FromMinutes(2);

    private readonly ILogger _logger;
    private readonly DiscordSocketClient _client;
    private readonly ConfigLoader<TicketConfig> _configLoader;
    private readonly TicketManager _ticketManager;
    private readonly TicketWorkflowService _workflow;
    private readonly TicketCardService _cardService;
    private readonly TicketDeletionQueue _deletions;
    private readonly TicketSootheService _soothe;
    private readonly ITicketHealthReporter _healthReporter;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _deletionScanInterval;
    private readonly TimeSpan _maintenanceInterval;

    public TicketMaintenanceService(
        ILogger logger,
        DiscordSocketClient client,
        ConfigLoader<TicketConfig> configLoader,
        TicketManager ticketManager,
        TicketWorkflowService workflow,
        TicketCardService cardService,
        TicketDeletionQueue deletions,
        TicketSootheService soothe)
        : this(logger, client, configLoader, ticketManager, workflow, cardService, deletions, soothe,
            healthReporter: null, timeProvider: null, deletionScanInterval: null, maintenanceInterval: null)
    {
    }

    internal TicketMaintenanceService(
        ILogger logger,
        DiscordSocketClient client,
        ConfigLoader<TicketConfig> configLoader,
        TicketManager ticketManager,
        TicketWorkflowService workflow,
        TicketCardService cardService,
        TicketDeletionQueue deletions,
        TicketSootheService soothe,
        ITicketHealthReporter? healthReporter = null,
        TimeProvider? timeProvider = null,
        TimeSpan? deletionScanInterval = null,
        TimeSpan? maintenanceInterval = null)
    {
        _logger = logger.ForContext("TicketService.TicketMaintenanceService");
        _client = client;
        _configLoader = configLoader;
        _ticketManager = ticketManager;
        _workflow = workflow;
        _cardService = cardService;
        _deletions = deletions;
        _soothe = soothe;
        _healthReporter = healthReporter ?? NullTicketHealthReporter.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _deletionScanInterval = deletionScanInterval ?? DeletionScanInterval;
        _maintenanceInterval = maintenanceInterval ?? MaintenanceInterval;
    }

    /// <summary>向健康监控注册周期维护任务声明（应在 <c>StartReporting</c> 之前调用）。</summary>
    public void RegisterHealthJobs()
    {
        _healthReporter.RegisterJobs(
        [
            new JobRegistrationSpec
            {
                JobId = MaintenanceJobId,
                DisplayName = MaintenanceDisplayName,
                NextExpectedStartAt = _timeProvider.GetUtcNow().AddSeconds(15),
                GracePeriodSeconds = (int)JobGracePeriod.TotalSeconds,
            }
        ]);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunReconcileWithHealthAsync(stoppingToken);

        var nextMaintenanceAt = _timeProvider.GetUtcNow() + _maintenanceInterval;
        await RunMaintenanceCycleWithHealthAsync(stoppingToken, nextMaintenanceAt);

        using var timer = new PeriodicTimer(_deletionScanInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await ProcessDeletionsWithHealthAsync(stoppingToken);

                if (_timeProvider.GetUtcNow() >= nextMaintenanceAt)
                {
                    nextMaintenanceAt = _timeProvider.GetUtcNow() + _maintenanceInterval;
                    await RunMaintenanceCycleWithHealthAsync(stoppingToken, nextMaintenanceAt);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            _logger.Critical(ex, "工单维护后台循环发生严重崩溃");
            _healthReporter.ReportIncident(
                "Ticket",
                IncidentSeverity.Critical,
                "工单维护后台循环严重崩溃",
                $"{ex.GetType().Name}: {ex.Message}",
                "maintenance-loop-crash");
            throw;
        }
    }

    internal async Task RunReconcileWithHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _healthReporter.RunJobAsync(
                ReconcileJobId,
                async ctx =>
                {
                    var stats = await ReconcileAsync(cancellationToken);
                    ctx.SetSummary($"活跃 {stats.ActiveCount} · 认领 {stats.Claimed} · 缺频道 {stats.MissingChannels} · 重发卡 {stats.Republished}/{stats.Republished + stats.RepublishFailed}");
                },
                new HealthJobOptions
                {
                    DisplayName = ReconcileDisplayName,
                    Timeout = ReconcileTimeout,
                    GracePeriod = JobGracePeriod,
                    NextExpectedStartAt = null,
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // 对账失败不能拦住自动通过
            _logger.Error(ex, "启动对账失败");
        }
    }

    internal async Task RunMaintenanceCycleWithHealthAsync(
        CancellationToken cancellationToken,
        DateTimeOffset? nextExpectedStartAt = null)
    {
        try
        {
            await _healthReporter.RunJobAsync(
                MaintenanceJobId,
                async ctx =>
                {
                    try
                    {
                        var approve = await ApproveDueTicketsAsync(cancellationToken);
                        var soothe = await SootheSilentTicketsAsync(cancellationToken);
                        var totalFailed = approve.Failed + soothe.Failed;
                        var summary = $"自动通过 {approve.Succeeded}/{approve.Due} · 自动安抚 {soothe.Processed}";
                        if (totalFailed > 0)
                        {
                            summary += $" · 失败 {totalFailed}";
                        }

                        ctx.SetSummary(summary);
                        if (totalFailed > 0)
                        {
                            ctx.MarkFailed($"自动通过失败 {approve.Failed} 个，自动安抚失败 {soothe.Failed} 个", important: false);
                        }
                    }
                    finally
                    {
                        ctx.SetNextExpectedStart(nextExpectedStartAt);
                    }
                },
                new HealthJobOptions
                {
                    DisplayName = MaintenanceDisplayName,
                    Timeout = JobTimeout,
                    GracePeriod = JobGracePeriod,
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "自动通过与安抚巡检失败");
        }
    }

    internal async Task ProcessDeletionsWithHealthAsync(CancellationToken cancellationToken)
    {
        var due = _deletions.GetDue(_timeProvider.GetUtcNow());
        if (due.Count == 0)
        {
            return;
        }

        try
        {
            await _healthReporter.RunJobAsync(
                ChannelDeleteJobId,
                async ctx =>
                {
                    var stats = await ProcessDeletionsAsync(due, cancellationToken);
                    ctx.SetSummary($"到期 {stats.Due} · 已删 {stats.Deleted} · 跳过 {stats.Dropped} · 重试 {stats.Retried} · 放弃 {stats.Abandoned}");
                    if (stats.Abandoned > 0)
                    {
                        ctx.MarkFailed($"有 {stats.Abandoned} 个归档频道删除重试耗尽已放弃", important: false);
                    }
                },
                new HealthJobOptions
                {
                    DisplayName = ChannelDeleteDisplayName,
                    Timeout = JobTimeout,
                    GracePeriod = JobGracePeriod,
                    NextExpectedStartAt = null,
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "归档频道删除扫描失败");
        }
    }

    /// <summary>
    /// 启动对账。只修复"能从磁盘状态推断出正确做法"的情况，其余留给人工。
    /// </summary>
    private async Task<ReconcileStats> ReconcileAsync(CancellationToken cancellationToken)
    {
        _deletions.Load();

        var activeTickets = _ticketManager.GetActiveTickets();
        var claimed = 0;
        var missingChannels = 0;
        var republished = 0;
        var republishFailed = 0;

        foreach (var ticket in activeTickets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_configLoader.Value.GuildConfigs.TryGetValue(ticket.GuildId, out var config))
            {
                _logger.Warning("对账跳过：工单所属服务器没有配置: {Ticket} GuildId={GuildId}", ticket, ticket.GuildId);
                continue;
            }

            var guild = _client.GetGuild(ticket.GuildId);
            if (guild is null)
            {
                _logger.Warning("对账跳过：Bot 不在该服务器内: {Ticket} GuildId={GuildId}", ticket, ticket.GuildId);
                continue;
            }

            // 已通过/已关闭却缺频道：按频道名认领上次建到一半的频道
            if (ticket.ChannelId == 0 && ticket.Status is TicketStatus.Open or TicketStatus.Closed)
            {
                var name = TicketWorkflowService.GetChannelName(ticket.Id);
                var channel = guild.TextChannels
                    .FirstOrDefault(c => c.CategoryId == config.TicketCategory && c.Name == name);

                if (channel is null)
                {
                    missingChannels++;
                    _logger.Warning("对账：工单已通过但找不到频道，需人工处理: {Ticket} ChannelName={ChannelName}",
                        ticket, name);
                    _healthReporter.ReportIncident(
                        "Ticket",
                        IncidentSeverity.Warning,
                        "对账发现工单缺失频道",
                        $"工单 {ticket}（GuildId={ticket.GuildId}, 期望频道名={name}）已处于 {ticket.Status} 状态但未找到频道，需人工处理。",
                        $"reconcile-missing-channel:{ticket.Id}");
                    continue;
                }

                ticket.ChannelId = channel.Id;
                await _ticketManager.SaveAsync(ticket);
                claimed++;
                _logger.Warning("对账：工单 {Ticket} 已认领频道 {ChannelId}", ticket, channel.Id);
                continue;
            }

            // 待审核却没有审核卡片：上次发卡片后崩溃，重发一张
            if (ticket.Status == TicketStatus.Pending && ticket.AuditMessageId == 0)
            {
                var ok = await _cardService.RepublishAuditCardAsync(guild, config, ticket);
                if (ok)
                {
                    republished++;
                }
                else
                {
                    republishFailed++;
                }

                _logger.Warning("对账：待审核工单缺审核卡片，已重发={Ok}: {Ticket}", ok, ticket);
            }
        }

        return new ReconcileStats(activeTickets.Count, claimed, missingChannels, republished, republishFailed);
    }

    /// <summary>
    /// 执行到期的归档频道删除。删除前校验频道类型（普通文字频道）、工单一致性与频道身份；
    /// 校验失败直接丢弃队列项，Discord API 失败则按 5 分钟退避、最多重试 3 次。
    /// </summary>
    private async Task<DeletionStats> ProcessDeletionsAsync(
        IReadOnlyList<PendingDeletion> due,
        CancellationToken cancellationToken)
    {
        var changed = false;
        var deleted = 0;
        var dropped = 0;
        var retried = 0;
        var abandonedCount = 0;

        foreach (var entry in due)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var guild = _client.GetGuild(entry.GuildId);
            if (guild is null)
            {
                Drop(entry, "Bot 不在服务器内");
                continue;
            }

            if (guild.GetChannel(entry.ChannelId) is not ITextChannel channel)
            {
                Drop(entry, "频道已不存在", expected: true);
                continue;
            }

            // 线程（SocketThreadChannel）与公告（SocketNewsChannel）都实现 ITextChannel，必须显式排除，
            // 否则队列被篡改时可能删到线程或公告频道
            if (channel is IThreadChannel or INewsChannel)
            {
                Drop(entry, $"频道类型不符（只允许普通文字频道，实际 {channel.GetType().Name}）");
                continue;
            }

            // 队列文件只是调度用的磁盘数据，可信源永远是工单本身
            var ticket = _ticketManager.LoadAny(entry.TicketId);
            if (ticket is null)
            {
                Drop(entry, "找不到对应工单，无法确认删除目标");
                continue;
            }

            if (ticket.GuildId != entry.GuildId || ticket.ChannelId != entry.ChannelId)
            {
                Drop(entry, $"队列条目与工单不一致（工单 GuildId={ticket.GuildId} ChannelId={ticket.ChannelId}）");
                continue;
            }

            if (ticket.Status != TicketStatus.Archived)
            {
                Drop(entry, $"工单状态为 {ticket.Status}，不是已归档");
                continue;
            }

            var expectedName = TicketWorkflowService.GetChannelName(ticket.Id);
            if (!string.Equals(channel.Name, expectedName, StringComparison.Ordinal))
            {
                Drop(entry, $"频道名不符（期望 {expectedName}，实际 {channel.Name}）");
                continue;
            }

            // 分组校验依赖服务器配置；配置缺失时只保留工单 + 频道名校验
            if (_configLoader.Value.GuildConfigs.TryGetValue(entry.GuildId, out var config)
                && channel.CategoryId != config.TicketCategory)
            {
                Drop(entry, $"频道分组不符（期望 {config.TicketCategory}，实际 {channel.CategoryId?.ToString() ?? "无分组"}）");
                continue;
            }

            // 删除目标一律以工单为准（entry.ChannelId 已在上面校验过一致性）
            var channelId = ticket.ChannelId;

            try
            {
                await channel.DeleteAsync(new RequestOptions
                {
                    AuditLogReason = $"归档工单 {ticket} 到期删除",
                });

                _deletions.Remove(channelId);
                changed = true;
                deleted++;
                _healthReporter.ResolveIncidentIfActive("Discord", $"channel-delete-abandoned:{entry.GuildId}", "归档频道删除已恢复正常");
                _logger.Info("归档频道已删除: {Ticket} ChannelId={ChannelId}", ticket, channelId);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
            {
                // 已被管理员手动删除：按成功处理，避免无效的退避重试
                _deletions.Remove(channelId);
                changed = true;
                dropped++;
                _logger.Info("归档频道已不存在（可能被手动删除），移除队列项: {Ticket} ChannelId={ChannelId}",
                    ticket, channelId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var abandoned = _deletions.RecordFailure(channelId, _timeProvider.GetUtcNow());
                changed = true;

                if (abandoned)
                {
                    abandonedCount++;
                    var permNote = ex is HttpException httpEx && httpEx.HttpCode == HttpStatusCode.Forbidden
                        ? "（HTTP 403 权限不足）"
                        : string.Empty;
                    _logger.Error(ex, "删除归档频道连续失败，已放弃: {Ticket} ChannelId={ChannelId}", ticket, channelId);
                    _healthReporter.ReportIncident(
                        "Discord",
                        IncidentSeverity.Error,
                        "归档频道删除重试耗尽已放弃",
                        $"工单 {ticket}（GuildId={entry.GuildId}, ChannelId={channelId}）{permNote}: {ex.GetType().Name}: {ex.Message}",
                        $"channel-delete-abandoned:{entry.GuildId}");
                }
                else
                {
                    retried++;
                    _logger.Warning(ex, "删除归档频道失败，5 分钟后重试: {Ticket} ChannelId={ChannelId}", ticket, channelId);
                }
            }
        }

        if (changed)
        {
            await _deletions.SaveAsync(cancellationToken);
        }

        return new DeletionStats(due.Count, deleted, dropped, retried, abandonedCount);

        // 校验失败都是确定性失败，直接丢弃条目；expected 表示属于正常情况（频道本来就已经没了）
        void Drop(PendingDeletion item, string reason, bool expected = false)
        {
            if (expected)
            {
                _logger.Info("删除队列：{Reason}，移除条目: TicketId={TicketId} ChannelId={ChannelId} GuildId={GuildId}",
                    reason, item.TicketId, item.ChannelId, item.GuildId);
            }
            else
            {
                _logger.Warning("删除队列：{Reason}，跳过删除并移除条目: TicketId={TicketId} ChannelId={ChannelId} GuildId={GuildId}",
                    reason, item.TicketId, item.ChannelId, item.GuildId);
            }

            _deletions.Remove(item.ChannelId);
            changed = true;
            dropped++;
        }
    }

    private async Task<ApproveStats> ApproveDueTicketsAsync(CancellationToken cancellationToken)
    {
        var due = _ticketManager.GetDueAutoApprove(_timeProvider.GetUtcNow());
        var succeeded = 0;
        var failed = 0;

        foreach (var ticket in due)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_ticketManager.TryBeginTransition(ticket.Id))
            {
                // 正在被管理员处理，下一轮再看
                continue;
            }

            try
            {
                if (!_configLoader.Value.GuildConfigs.TryGetValue(ticket.GuildId, out var config))
                {
                    _logger.Warning("自动通过跳过：服务器没有配置: {Ticket} GuildId={GuildId}", ticket, ticket.GuildId);
                    continue;
                }

                var guild = _client.GetGuild(ticket.GuildId);
                if (guild is null)
                {
                    _logger.Warning("自动通过跳过：Bot 不在该服务器内: {Ticket}", ticket);
                    continue;
                }

                var result = await _workflow.ApproveAsync(
                    guild, config, ticket, TicketActor.System, isAutoApprove: true);

                if (result.Success)
                {
                    succeeded++;
                    _healthReporter.ResolveIncidentIfActive("Ticket", $"auto-approve:{ticket.GuildId}", "工单自动通过已恢复正常");
                }
                else
                {
                    failed++;
                    _healthReporter.ReportIncident(
                        "Ticket",
                        IncidentSeverity.Error,
                        "工单自动通过失败",
                        $"工单 {ticket}（GuildId={ticket.GuildId}）: {result.Message}",
                        $"auto-approve:{ticket.GuildId}");
                }

                _logger.Info("自动通过: {Ticket} 结果={Success} {Message}", ticket, result.Success, result.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                _logger.Error(ex, "自动通过失败: {Ticket}", ticket);
                _healthReporter.ReportIncident(
                    "Ticket",
                    IncidentSeverity.Error,
                    "工单自动通过异常",
                    $"工单 {ticket}（GuildId={ticket.GuildId}）: {ex.GetType().Name}: {ex.Message}",
                    $"auto-approve:{ticket.GuildId}");
            }
            finally
            {
                _ticketManager.EndTransition(ticket.Id);
            }
        }

        return new ApproveStats(due.Count, succeeded, failed);
    }

    /// <summary>
    /// 自动通过的工单在约定时间内没有管理组发言时，向提交人发送安抚消息。
    /// 只做本地条件筛选，真正需要访问 Discord 的工单才占用处理权。
    /// </summary>
    private async Task<SootheStats> SootheSilentTicketsAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var processed = 0;
        var failed = 0;

        foreach (var ticket in _ticketManager.GetActiveTickets())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_configLoader.Value.GuildConfigs.TryGetValue(ticket.GuildId, out var config))
            {
                continue;
            }

            if (!TicketSootheService.ShouldProcess(ticket, config, now))
            {
                continue;
            }

            var guild = _client.GetGuild(ticket.GuildId);
            if (guild is null)
            {
                _logger.Warning("自动安抚跳过：Bot 不在该服务器内: {Ticket} GuildId={GuildId}", ticket, ticket.GuildId);
                continue;
            }

            if (!_ticketManager.TryBeginTransition(ticket.Id))
            {
                // 正在被管理员处理，下一轮再看
                continue;
            }

            try
            {
                await _soothe.ProcessAsync(guild, config, ticket, cancellationToken);
                processed++;
                _healthReporter.ResolveIncidentIfActive("Ticket", $"auto-soothe:{ticket.GuildId}", "工单自动安抚已恢复正常");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new SootheStats(processed, failed);
            }
            catch (Exception ex)
            {
                failed++;
                _logger.Error(ex, "自动安抚失败，下一轮重试: {Ticket}", ticket);
                _healthReporter.ReportIncident(
                    "Ticket",
                    IncidentSeverity.Warning,
                    "工单自动安抚失败",
                    $"工单 {ticket}（GuildId={ticket.GuildId}）: {ex.GetType().Name}: {ex.Message}",
                    $"auto-soothe:{ticket.GuildId}");
            }
            finally
            {
                _ticketManager.EndTransition(ticket.Id);
            }
        }

        return new SootheStats(processed, failed);
    }

    private readonly record struct ReconcileStats(
        int ActiveCount,
        int Claimed,
        int MissingChannels,
        int Republished,
        int RepublishFailed);

    private readonly record struct DeletionStats(
        int Due,
        int Deleted,
        int Dropped,
        int Retried,
        int Abandoned);

    private readonly record struct ApproveStats(int Due, int Succeeded, int Failed);

    private readonly record struct SootheStats(int Processed, int Failed);
}
