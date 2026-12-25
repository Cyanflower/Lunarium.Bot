using System.Text;
using System.Threading.Channels;

using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.Framework.Health;

internal enum HealthFallbackMode
{
    MonitorUnavailableFallback,
    DirectLocal
}

internal interface IHealthFallbackSink
{
    void OnIncidentFallback(
        string botId,
        int pid,
        string? systemdUnit,
        IncidentReportRequest incident,
        HealthFallbackMode mode,
        string? failureReason);

    void OnIncidentDeliveredToMonitor(
        string botId,
        int pid,
        string? systemdUnit,
        IncidentReportRequest incident);

    void OnJobFailureFallback(
        string botId,
        int pid,
        string? systemdUnit,
        JobFinishRequest jobFinish,
        HealthFallbackMode mode,
        string? failureReason);

    void OnMonitorUnreachable(
        string botId,
        int pid,
        string? systemdUnit,
        string monitorEndpoint,
        TimeSpan unreachableDuration,
        string? lastError);

    void OnMonitorRecovered(
        string botId,
        int pid,
        string? systemdUnit,
        string monitorEndpoint,
        TimeSpan unreachableDuration);
}

/// <summary>
/// 将健康上报失败/直连事件与 Monitor 反向哨兵事件异步桥接到 <see cref="IOpsAlertNotifier"/>。
/// 使用有界队列与后台单消费者，确保绝不阻塞业务线程或 <see cref="HealthReporter"/> 循环。
/// </summary>
internal sealed class HealthFallbackSink : IHealthFallbackSink, IAsyncDisposable
{
    private const int QueueCapacity = 64;
    private const string SourceTagFallback = "本地回退";
    private const string SourceTagDirect = "直连";
    private const string SourceTagSentinel = "反向哨兵";

    private readonly ILogger _logger;
    private readonly IOpsAlertNotifier _alertNotifier;
    private readonly Func<HealthFallbackConfig> _fallbackConfigProvider;
    private readonly Channel<QueuedAlert> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lifecycleLock = new();
    private readonly Dictionary<string, int> _queuedAlertKeyCounts = new(StringComparer.Ordinal);

    private Task? _consumerTask;
    private TaskCompletionSource _idleTcs = CreateCompletedTcs();
    private int _pendingCount;
    private int _disposed;

    public HealthFallbackSink(
        ILogger logger,
        IOpsAlertNotifier alertNotifier,
        Func<HealthFallbackConfig> fallbackConfigProvider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(alertNotifier);
        ArgumentNullException.ThrowIfNull(fallbackConfigProvider);

        _logger = logger.ForContext("HealthFallbackSink");
        _alertNotifier = alertNotifier;
        _fallbackConfigProvider = fallbackConfigProvider;

        _channel = Channel.CreateBounded<QueuedAlert>(
            new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            dropped =>
            {
                _logger.Warning(
                    "健康回退告警队列已满，丢弃最旧告警: BotId={BotId}, Title={Title}",
                    dropped.Request.Card.BotId,
                    dropped.Request.Card.Title);
                ReleaseQueuedKey(dropped.TrackedAlertKey);
                DecrementPending();
            });
    }

    public void OnIncidentFallback(
        string botId,
        int pid,
        string? systemdUnit,
        IncidentReportRequest incident,
        HealthFallbackMode mode,
        string? failureReason)
    {
        var cfg = _fallbackConfigProvider();
        if (!cfg.Enabled)
        {
            return;
        }

        var sourceTag = mode == HealthFallbackMode.DirectLocal ? SourceTagDirect : SourceTagFallback;
        var dedupeKey = string.IsNullOrWhiteSpace(incident.DedupeKey) ? null : incident.DedupeKey.Trim();

        if (incident.Resolved)
        {
            if (dedupeKey is null || !IsKeyActiveOrQueued(dedupeKey))
            {
                return;
            }

            Enqueue(new OpsAlertRequest(
                new OpsAlertCard(
                    Severity: incident.Severity,
                    IsRecovery: true,
                    Title: incident.Title,
                    BotId: botId,
                    Pid: pid,
                    SystemdUnit: systemdUnit,
                    SourceTag: sourceTag,
                    Category: incident.Category,
                    Detail: AppendFailureReason(incident.Detail, mode, failureReason),
                    OccurredAt: incident.OccurredAt),
                DedupeKey: dedupeKey));
            return;
        }

        // IncidentSeverity 数值越小越严重（Critical=0 < Error=1 < Warning=2 < Info=3）
        if (incident.Severity > cfg.MinSeverity)
        {
            return;
        }

        Enqueue(new OpsAlertRequest(
            new OpsAlertCard(
                Severity: incident.Severity,
                IsRecovery: false,
                Title: incident.Title,
                BotId: botId,
                Pid: pid,
                SystemdUnit: systemdUnit,
                SourceTag: sourceTag,
                Category: incident.Category,
                Detail: AppendFailureReason(incident.Detail, mode, failureReason),
                OccurredAt: incident.OccurredAt),
            DedupeKey: dedupeKey));
    }

    public void OnIncidentDeliveredToMonitor(
        string botId,
        int pid,
        string? systemdUnit,
        IncidentReportRequest incident)
    {
        var cfg = _fallbackConfigProvider();
        if (!cfg.Enabled || !incident.Resolved || string.IsNullOrWhiteSpace(incident.DedupeKey))
        {
            return;
        }

        var dedupeKey = incident.DedupeKey.Trim();
        if (!IsKeyActiveOrQueued(dedupeKey))
        {
            return;
        }

        Enqueue(new OpsAlertRequest(
            new OpsAlertCard(
                Severity: IncidentSeverity.Info,
                IsRecovery: true,
                Title: incident.Title,
                BotId: botId,
                Pid: pid,
                SystemdUnit: systemdUnit,
                SourceTag: SourceTagFallback,
                Category: incident.Category,
                Detail: AppendNote(incident.Detail, "已通过 HealthMonitor 恢复上报，同步关闭本地回退告警。"),
                OccurredAt: incident.OccurredAt),
            DedupeKey: dedupeKey));
    }

    public void OnJobFailureFallback(
        string botId,
        int pid,
        string? systemdUnit,
        JobFinishRequest jobFinish,
        HealthFallbackMode mode,
        string? failureReason)
    {
        var cfg = _fallbackConfigProvider();
        if (!cfg.Enabled || jobFinish.Success || !jobFinish.Important || IncidentSeverity.Critical > cfg.MinSeverity)
        {
            return;
        }

        var sourceTag = mode == HealthFallbackMode.DirectLocal ? SourceTagDirect : SourceTagFallback;
        var detailSb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(jobFinish.ErrorMessage))
        {
            detailSb.Append(jobFinish.ErrorMessage.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(jobFinish.FormatInfo))
        {
            detailSb.Append(jobFinish.FormatInfo.Trim());
        }

        var detail = AppendFailureReason(
            detailSb.Length > 0 ? detailSb.ToString() : null,
            mode,
            failureReason);

        Enqueue(new OpsAlertRequest(
            new OpsAlertCard(
                Severity: IncidentSeverity.Critical,
                IsRecovery: false,
                Title: $"重要任务执行失败: {jobFinish.JobId}",
                BotId: botId,
                Pid: pid,
                SystemdUnit: systemdUnit,
                SourceTag: sourceTag,
                Category: "Job",
                Detail: detail,
                OccurredAt: jobFinish.FinishedAt),
            DedupeKey: $"job:{botId}:{jobFinish.JobId}"));
    }

    public void OnMonitorUnreachable(
        string botId,
        int pid,
        string? systemdUnit,
        string monitorEndpoint,
        TimeSpan unreachableDuration,
        string? lastError)
    {
        var cfg = _fallbackConfigProvider();
        if (!cfg.Enabled || cfg.MonitorUnreachableAlertSeconds <= 0)
        {
            return;
        }

        var detailSb = new StringBuilder();
        detailSb.AppendLine($"**监控端点**: `{monitorEndpoint}`");
        detailSb.AppendLine($"**已失联时长**: `{OpsAlertCardBuilder.FormatDuration(unreachableDuration)}`");
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            detailSb.Append($"**最近错误**: {lastError.Trim()}");
        }

        Enqueue(new OpsAlertRequest(
            new OpsAlertCard(
                Severity: IncidentSeverity.Error,
                IsRecovery: false,
                Title: "HealthMonitor 持续不可达",
                BotId: botId,
                Pid: pid,
                SystemdUnit: systemdUnit,
                SourceTag: SourceTagSentinel,
                Category: "HealthMonitor",
                Detail: detailSb.ToString().TrimEnd(),
                OccurredAt: DateTimeOffset.UtcNow),
            DedupeKey: BuildSentinelDedupeKey(botId)));
    }

    public void OnMonitorRecovered(
        string botId,
        int pid,
        string? systemdUnit,
        string monitorEndpoint,
        TimeSpan unreachableDuration)
    {
        var cfg = _fallbackConfigProvider();
        if (!cfg.Enabled || cfg.MonitorUnreachableAlertSeconds <= 0)
        {
            return;
        }

        Enqueue(new OpsAlertRequest(
            new OpsAlertCard(
                Severity: IncidentSeverity.Error,
                IsRecovery: true,
                Title: "HealthMonitor 已恢复连接",
                BotId: botId,
                Pid: pid,
                SystemdUnit: systemdUnit,
                SourceTag: SourceTagSentinel,
                Category: "HealthMonitor",
                Detail: $"**监控端点**: `{monitorEndpoint}`",
                OccurredAt: DateTimeOffset.UtcNow,
                DowntimeDuration: unreachableDuration),
            DedupeKey: BuildSentinelDedupeKey(botId)));
    }

    internal async Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Task waitTask;
        lock (_lifecycleLock)
        {
            if (_pendingCount <= 0)
            {
                return;
            }

            waitTask = _idleTcs.Task;
        }

        await waitTask.WaitAsync(timeout, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();

        Task? consumer;
        lock (_lifecycleLock)
        {
            consumer = _consumerTask;
        }

        if (consumer is not null)
        {
            try
            {
                await DrainAsync(TimeSpan.FromMilliseconds(500));
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                await consumer.WaitAsync(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
            }
        }

        _cts.Dispose();
    }

    private void Enqueue(OpsAlertRequest request)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        string? trackedKey = !request.Card.IsRecovery && !string.IsNullOrWhiteSpace(request.DedupeKey)
            ? request.DedupeKey.Trim()
            : null;

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_pendingCount == 0)
            {
                _idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _pendingCount++;
            if (trackedKey is not null)
            {
                _queuedAlertKeyCounts[trackedKey] = _queuedAlertKeyCounts.GetValueOrDefault(trackedKey) + 1;
            }

            _consumerTask ??= Task.Run(() => ConsumeLoopAsync(_cts.Token));
        }

        if (!_channel.Writer.TryWrite(new QueuedAlert(request, trackedKey)))
        {
            ReleaseQueuedKey(trackedKey);
            DecrementPending();
        }
    }

    private async Task ConsumeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await _alertNotifier.SendAsync(item.Request, cancellationToken: cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.Warning(
                        ex,
                        "发送健康回退告警异常: BotId={BotId}, Title={Title}",
                        item.Request.Card.BotId,
                        item.Request.Card.Title);
                }
                finally
                {
                    ReleaseQueuedKey(item.TrackedAlertKey);
                    DecrementPending();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "健康回退告警消费循环异常退出");
        }
    }

    private bool IsKeyActiveOrQueued(string dedupeKey)
    {
        if (_alertNotifier.IsDedupeKeyActive(dedupeKey))
        {
            return true;
        }

        lock (_lifecycleLock)
        {
            return _queuedAlertKeyCounts.TryGetValue(dedupeKey, out var count) && count > 0;
        }
    }

    private void ReleaseQueuedKey(string? trackedKey)
    {
        if (trackedKey is null)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (!_queuedAlertKeyCounts.TryGetValue(trackedKey, out var count))
            {
                return;
            }

            if (count <= 1)
            {
                _queuedAlertKeyCounts.Remove(trackedKey);
            }
            else
            {
                _queuedAlertKeyCounts[trackedKey] = count - 1;
            }
        }
    }

    private void DecrementPending()
    {
        lock (_lifecycleLock)
        {
            if (_pendingCount > 0)
            {
                _pendingCount--;
            }

            if (_pendingCount == 0)
            {
                _idleTcs.TrySetResult();
            }
        }
    }

    private static string BuildSentinelDedupeKey(string botId) => $"monitor-unreachable:{botId}";

    private static string? AppendFailureReason(string? detail, HealthFallbackMode mode, string? failureReason)
    {
        if (mode != HealthFallbackMode.MonitorUnavailableFallback || string.IsNullOrWhiteSpace(failureReason))
        {
            return detail;
        }

        return AppendNote(detail, $"HealthMonitor 上报失败: {failureReason.Trim()}");
    }

    private static string AppendNote(string? detail, string note)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return note;
        }

        return $"{detail.TrimEnd()}\n\n{note}";
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private readonly record struct QueuedAlert(OpsAlertRequest Request, string? TrackedAlertKey);
}
