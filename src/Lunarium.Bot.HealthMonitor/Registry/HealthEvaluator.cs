using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.Registry;

/// <summary>
/// 周期状态巡检对账器（默认 10s 一次，因粒度为秒级故使用 <see cref="PeriodicTimer"/>）。
/// 采用「采集候选 → 锁外只读探查 → 代际校验提交并告警」三阶段模型。
/// </summary>
public sealed class HealthEvaluator : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly BotRegistryService _registry;
    private readonly IBotOfflineDiagnosticProbe _offlineProbe;
    private readonly IDashboardNotifier _dashboardNotifier;
    private readonly MonitorOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _disposed;

    public HealthEvaluator(
        ILogger logger,
        BotRegistryService registry,
        IBotOfflineDiagnosticProbe offlineProbe,
        IDashboardNotifier dashboardNotifier,
        MonitorOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(offlineProbe);
        ArgumentNullException.ThrowIfNull(dashboardNotifier);
        ArgumentNullException.ThrowIfNull(options);

        _logger = logger.ForContext("HealthEvaluator");
        _registry = registry;
        _offlineProbe = offlineProbe;
        _dashboardNotifier = dashboardNotifier;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _loopTask is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(token));
            _logger.Info("健康巡检对账器已启动（间隔 {Interval}s）", _options.EvaluateIntervalSeconds);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loopTask;

        lock (_lifecycleLock)
        {
            cts = _cts;
            loopTask = _loopTask;
            _cts = null;
            _loopTask = null;
        }

        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            if (loopTask is not null)
            {
                try
                {
                    await loopTask;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
        finally
        {
            cts.Dispose();
            _logger.Info("健康巡检对账器已停止");
        }
    }

    /// <summary>执行单轮状态对账（供定时循环及单元测试直接调用）。</summary>
    public async Task EvaluateOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var scan = _registry.CollectEvaluationCandidates(now);
        var pendingAlerts = new List<PendingAlert>(scan.JobAlerts);
        var dirtyBotIds = scan.DirtyBotIds;
        var systemDirty = scan.SystemDirty;

        foreach (var candidate in scan.OfflineCandidates)
        {
            OfflineDiagnosticResult? diagnostic = null;
            if (_options.EnableSystemdProbe)
            {
                try
                {
                    diagnostic = await _offlineProbe.ProbeAsync(
                        candidate.SystemdUnit,
                        candidate.Pid,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.Warning(
                        ex,
                        "失联诊断探针执行失败: BotId={BotId}, Unit={Unit}, Pid={Pid}",
                        candidate.BotId,
                        candidate.SystemdUnit ?? "(none)",
                        candidate.Pid);
                }
            }

            var offlineAlert = _registry.CommitOfflineTransition(
                candidate,
                diagnostic,
                _timeProvider.GetUtcNow());

            if (offlineAlert is not null)
            {
                pendingAlerts.Add(offlineAlert);
                dirtyBotIds.Add(candidate.BotId);
                systemDirty = true;
            }
        }

        foreach (var botId in dirtyBotIds)
        {
            _dashboardNotifier.MarkBotDirty(botId);
        }

        if (systemDirty)
        {
            _dashboardNotifier.MarkSystemDirty();
        }

        await _registry.DispatchAlertsAsync(pendingAlerts, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync();
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.EvaluateIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await EvaluateOnceAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "健康巡检轮次执行异常");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
