using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Threading.Channels;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.Framework.Health;

internal sealed class HealthReporterOptions
{
    public TimeSpan RegisterRetryInterval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(1.5);
    public int MinHeartbeatIntervalSeconds { get; init; } = 5;
    public int EventQueueCapacity { get; init; } = 128;
    public TimeSpan DrainOnStopTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeProvider? TimeProvider { get; init; }
    public int? MonitorUnreachableAlertSecondsOverride { get; init; }

    public string? BotIdOverride { get; init; }
    public string? BinNameOverride { get; init; }
    public string? VersionOverride { get; init; }
    public string? StartupIdOverride { get; init; }
    public int? PidOverride { get; init; }
    public DateTimeOffset? StartedAtOverride { get; init; }
    public string? SystemdUnitOverride { get; init; }
}

/// <summary>
/// 后台健康上报引擎：复用 <see cref="LocalHttpClient"/>，负责自动注册、心跳循环、有界事件上报与 <c>NeedReRegister</c> 自愈。
/// 所有异常均在内部消化记录，绝不影响业务 Bot 主流程。
/// </summary>
internal sealed class HealthReporter : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly HealthReporterOptions _options;
    private readonly Func<(string ConnectionState, int LatencyMs)> _stateProvider;
    private readonly LocalHttpClient _client;
    private readonly BotIdentity _identity;
    private readonly IHealthFallbackSink? _fallbackSink;
    private readonly TimeProvider _timeProvider;
    private readonly string _monitorEndpoint;
    private readonly int _monitorUnreachableAlertSeconds;
    private readonly Channel<QueuedReport> _eventChannel;
    private readonly SemaphoreSlim _registerLock = new(1, 1);
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly CancellationTokenSource _loopCts = new();
    private readonly Lock _initialJobsLock = new();
    private readonly Lock _latestPanelsLock = new();
    private readonly Lock _reachabilityLock = new();
    private readonly object _lifecycleLock = new();
    private readonly TaskCompletionSource _stoppedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private List<JobRegistrationSpec> _initialJobs = [];
    private readonly Dictionary<string, string> _knownJobDisplayNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PanelReportRequest> _latestPanels = new(StringComparer.Ordinal);
    private DateTimeOffset? _unreachableSince;
    private bool _unreachableAlertSent;
    private string? _lastMonitorError;
    private string? _runId;
    private int _heartbeatIntervalSeconds = 15;
    private Task? _heartbeatLoopTask;
    private Task? _eventLoopTask;
    private int _started;
    private int _stopState;
    private int _disposed;

    public HealthReporter(
        HealthConfig config,
        ILogger logger,
        Func<(string ConnectionState, int LatencyMs)> stateProvider,
        HealthReporterOptions? options = null,
        IHealthFallbackSink? fallbackSink = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(stateProvider);

        _logger = logger.ForContext("HealthReporter");
        _options = options ?? new HealthReporterOptions();
        _stateProvider = stateProvider;
        _identity = ResolveIdentity(config, _options);
        _fallbackSink = fallbackSink;
        _timeProvider = _options.TimeProvider ?? TimeProvider.System;
        var baseAddress = config.BuildBaseAddress();
        _monitorEndpoint = baseAddress.ToString().TrimEnd('/');
        _monitorUnreachableAlertSeconds = Math.Max(
            0,
            _options.MonitorUnreachableAlertSecondsOverride ?? config.Fallback.MonitorUnreachableAlertSeconds);

        var authToken = config.ResolveAuthToken(_logger);
        _client = new LocalHttpClient(_logger, new LocalHttpClientOptions
        {
            BaseAddress = baseAddress,
            AuthToken = authToken,
            Timeout = _options.HttpTimeout,
        });

        _eventChannel = Channel.CreateBounded<QueuedReport>(
            new BoundedChannelOptions(Math.Max(1, _options.EventQueueCapacity))
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            dropped =>
            {
                _logger.Warning(
                    "健康上报事件队列已满，丢弃最旧上报: Kind={Kind}, Key={Key}",
                    dropped.Kind,
                    dropped.Key);
            });
    }

    internal string BotId => _identity.BotId;

    internal string StartupId => _identity.StartupId;

    internal string? CurrentRunId => Volatile.Read(ref _runId);

    internal int HeartbeatIntervalSeconds => Volatile.Read(ref _heartbeatIntervalSeconds);

    public void RegisterInitialJobs(IEnumerable<JobRegistrationSpec> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        var sanitized = new List<JobRegistrationSpec>();
        foreach (var job in jobs)
        {
            if (sanitized.Count >= HealthProtoLimits.MaxInitialJobs)
            {
                _logger.Warning(
                    "初始调度任务数量超过上限 {Limit}，多余条目已忽略: BotId={BotId}",
                    HealthProtoLimits.MaxInitialJobs,
                    _identity.BotId);
                break;
            }

            if (string.IsNullOrWhiteSpace(job.JobId))
            {
                continue;
            }

            sanitized.Add(new JobRegistrationSpec
            {
                JobId = HealthProtoLimits.Truncate(job.JobId.Trim(), HealthProtoLimits.MaxKeyLength)!,
                DisplayName = HealthProtoLimits.Truncate(job.DisplayName, HealthProtoLimits.MaxKeyLength),
                NextExpectedStartAt = job.NextExpectedStartAt,
                GracePeriodSeconds = Math.Max(0, job.GracePeriodSeconds),
            });
        }

        lock (_initialJobsLock)
        {
            _initialJobs = sanitized;
            foreach (var job in sanitized)
            {
                RecordKnownJobDisplayNameLocked(job.JobId, job.DisplayName);
            }
        }
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _stopState) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (Volatile.Read(ref _started) != 0)
            {
                return;
            }

            Volatile.Write(ref _started, 1);
            _logger.Info(
                "启动健康上报引擎: BotId={BotId}, BinName={BinName}, Version={Version}, Pid={Pid}, Unit={Unit}",
                _identity.BotId,
                _identity.BinName,
                _identity.Version,
                _identity.Pid,
                _identity.SystemdUnit ?? "(none)");

            _heartbeatLoopTask = Task.Run(() => HeartbeatLoopAsync(_loopCts.Token));
            _eventLoopTask = Task.Run(() => EventLoopAsync(_loopCts.Token));
        }
    }

    public void EnqueueJobStart(
        string jobId,
        string execId,
        DateTimeOffset startedAt,
        string? displayName = null,
        DateTimeOffset? deadlineAt = null,
        int gracePeriodSeconds = 120,
        string? startMessage = null)
    {
        if (Volatile.Read(ref _stopState) != 0 || string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(execId))
        {
            return;
        }

        var payload = new JobStartRequest
        {
            RunId = string.Empty,
            JobId = HealthProtoLimits.Truncate(jobId.Trim(), HealthProtoLimits.MaxKeyLength)!,
            ExecId = HealthProtoLimits.Truncate(execId.Trim(), HealthProtoLimits.MaxKeyLength)!,
            DisplayName = HealthProtoLimits.Truncate(displayName, HealthProtoLimits.MaxKeyLength),
            StartedAt = startedAt,
            DeadlineAt = deadlineAt,
            GracePeriodSeconds = Math.Max(0, gracePeriodSeconds),
            StartMessage = HealthProtoLimits.Truncate(startMessage, HealthProtoLimits.MaxTitleLength),
        };

        UpdateInitialJobOnStart(payload.JobId, payload.DisplayName, payload.GracePeriodSeconds);
        _eventChannel.Writer.TryWrite(QueuedReport.ForJobStart(payload));
    }

    public void EnqueueJobFinish(
        string jobId,
        string execId,
        DateTimeOffset finishedAt,
        long durationMs,
        bool success,
        bool important,
        string? formatInfo = null,
        string? errorMessage = null,
        DateTimeOffset? nextExpectedStartAt = null,
        int gracePeriodSeconds = 120)
    {
        if (Volatile.Read(ref _stopState) != 0 || string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(execId))
        {
            return;
        }

        var payload = new JobFinishRequest
        {
            RunId = string.Empty,
            JobId = HealthProtoLimits.Truncate(jobId.Trim(), HealthProtoLimits.MaxKeyLength)!,
            ExecId = HealthProtoLimits.Truncate(execId.Trim(), HealthProtoLimits.MaxKeyLength)!,
            FinishedAt = finishedAt,
            DurationMs = Math.Max(0, durationMs),
            Success = success,
            Important = important,
            FormatInfo = HealthProtoLimits.Truncate(formatInfo, HealthProtoLimits.MaxFormatInfoLength),
            ErrorMessage = HealthProtoLimits.Truncate(errorMessage, HealthProtoLimits.MaxDetailLength),
            NextExpectedStartAt = nextExpectedStartAt,
            GracePeriodSeconds = Math.Max(0, gracePeriodSeconds),
        };

        UpdateInitialJobOnFinish(payload.JobId, payload.NextExpectedStartAt, payload.GracePeriodSeconds);
        _eventChannel.Writer.TryWrite(QueuedReport.ForJobFinish(payload));
    }

    public void EnqueueIncident(
        string category,
        IncidentSeverity severity,
        string title,
        string? detail = null,
        string? dedupeKey = null,
        bool resolved = false,
        DateTimeOffset? occurredAt = null)
    {
        if (Volatile.Read(ref _stopState) != 0 || string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var payload = new IncidentReportRequest
        {
            RunId = string.Empty,
            Category = HealthProtoLimits.Truncate(category.Trim(), HealthProtoLimits.MaxKeyLength)!,
            Severity = severity,
            Title = HealthProtoLimits.Truncate(title.Trim(), HealthProtoLimits.MaxTitleLength)!,
            Detail = HealthProtoLimits.Truncate(detail, HealthProtoLimits.MaxDetailLength),
            DedupeKey = HealthProtoLimits.Truncate(
                string.IsNullOrWhiteSpace(dedupeKey) ? null : dedupeKey.Trim(),
                HealthProtoLimits.MaxKeyLength),
            Resolved = resolved,
            OccurredAt = occurredAt ?? DateTimeOffset.UtcNow,
        };

        _eventChannel.Writer.TryWrite(QueuedReport.ForIncident(payload));
    }

    public void EnqueuePanel(
        string panelId,
        string title,
        PanelStatusLevel statusLevel,
        string? description = null,
        IReadOnlyList<PanelFieldSpec>? fields = null,
        DateTimeOffset? updatedAt = null)
    {
        if (Volatile.Read(ref _stopState) != 0
            || string.IsNullOrWhiteSpace(panelId)
            || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var normalizedId = HealthProtoLimits.Truncate(panelId.Trim(), HealthProtoLimits.MaxKeyLength)!;
        List<PanelFieldSpec>? sanitizedFields = null;
        if (fields is { Count: > 0 })
        {
            sanitizedFields = new List<PanelFieldSpec>(Math.Min(fields.Count, HealthProtoLimits.MaxPanelFields));
            foreach (var field in fields)
            {
                if (sanitizedFields.Count >= HealthProtoLimits.MaxPanelFields)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(field.Name) || string.IsNullOrWhiteSpace(field.Value))
                {
                    continue;
                }

                sanitizedFields.Add(new PanelFieldSpec
                {
                    Name = HealthProtoLimits.Truncate(field.Name.Trim(), HealthProtoLimits.MaxPanelFieldNameLength)!,
                    Value = HealthProtoLimits.Truncate(field.Value, HealthProtoLimits.MaxPanelFieldValueLength)!,
                    Inline = field.Inline,
                });
            }
        }

        var payload = new PanelReportRequest
        {
            RunId = string.Empty,
            PanelId = normalizedId,
            Title = HealthProtoLimits.Truncate(title.Trim(), HealthProtoLimits.MaxTitleLength)!,
            StatusLevel = statusLevel,
            Description = HealthProtoLimits.Truncate(description, HealthProtoLimits.MaxPanelDescriptionLength),
            Fields = sanitizedFields,
            UpdatedAt = updatedAt ?? _timeProvider.GetUtcNow(),
        };

        lock (_latestPanelsLock)
        {
            if (!_latestPanels.ContainsKey(normalizedId) && _latestPanels.Count >= HealthProtoLimits.MaxPanelsPerBot)
            {
                _logger.Warning(
                    "附属面板数量已达上限 {Limit}，忽略新面板: BotId={BotId}, PanelId={PanelId}",
                    HealthProtoLimits.MaxPanelsPerBot,
                    _identity.BotId,
                    normalizedId);
                return;
            }

            _latestPanels[normalizedId] = payload;
        }

        _eventChannel.Writer.TryWrite(QueuedReport.ForPanel(payload));
    }

    public async Task StopAsync(string? reason = null, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _stopState) == 2)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _stopState, 1, 0) != 0)
        {
            await _stoppedTcs.Task.WaitAsync(cancellationToken);
            return;
        }

        try
        {
            Task? heartbeatLoop;
            Task? eventLoop;

            lock (_lifecycleLock)
            {
                heartbeatLoop = _heartbeatLoopTask;
                eventLoop = _eventLoopTask;
            }

            _eventChannel.Writer.TryComplete();

            if (eventLoop is not null && _options.DrainOnStopTimeout > TimeSpan.Zero)
            {
                try
                {
                    await eventLoop.WaitAsync(_options.DrainOnStopTimeout, cancellationToken);
                }
                catch (TimeoutException)
                {
                }
                catch (OperationCanceledException)
                {
                }
            }

            try
            {
                _loopCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            var runId = Volatile.Read(ref _runId);
            if (!string.IsNullOrWhiteSpace(runId))
            {
                await SendShutdownAsync(runId, reason, cancellationToken);
                Volatile.Write(ref _runId, null);
            }

            if (heartbeatLoop is not null)
            {
                await AwaitLoopSilentlyAsync(heartbeatLoop);
            }

            if (eventLoop is not null)
            {
                await AwaitLoopSilentlyAsync(eventLoop);
            }
        }
        finally
        {
            DisposeResources();
            Volatile.Write(ref _stopState, 2);
            _stoppedTcs.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync("Disposing");
    }

    private void UpdateInitialJobOnStart(string jobId, string? displayName, int gracePeriodSeconds)
    {
        lock (_initialJobsLock)
        {
            RecordKnownJobDisplayNameLocked(jobId, displayName);

            for (var i = 0; i < _initialJobs.Count; i++)
            {
                if (!string.Equals(_initialJobs[i].JobId, jobId, StringComparison.Ordinal))
                {
                    continue;
                }

                _initialJobs[i] = _initialJobs[i] with
                {
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? _initialJobs[i].DisplayName : displayName,
                    NextExpectedStartAt = null,
                    GracePeriodSeconds = gracePeriodSeconds,
                };
                return;
            }
        }
    }

    private void UpdateInitialJobOnFinish(string jobId, DateTimeOffset? nextExpectedStartAt, int gracePeriodSeconds)
    {
        lock (_initialJobsLock)
        {
            for (var i = 0; i < _initialJobs.Count; i++)
            {
                if (!string.Equals(_initialJobs[i].JobId, jobId, StringComparison.Ordinal))
                {
                    continue;
                }

                _initialJobs[i] = _initialJobs[i] with
                {
                    NextExpectedStartAt = nextExpectedStartAt,
                    GracePeriodSeconds = gracePeriodSeconds,
                };
                return;
            }

            if (nextExpectedStartAt is not null && _initialJobs.Count < HealthProtoLimits.MaxInitialJobs)
            {
                _initialJobs.Add(new JobRegistrationSpec
                {
                    JobId = jobId,
                    DisplayName = _knownJobDisplayNames.GetValueOrDefault(jobId),
                    NextExpectedStartAt = nextExpectedStartAt,
                    GracePeriodSeconds = gracePeriodSeconds,
                });
            }
        }
    }

    private void RecordKnownJobDisplayNameLocked(string jobId, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return;
        }

        if (_knownJobDisplayNames.ContainsKey(jobId) || _knownJobDisplayNames.Count < HealthProtoLimits.MaxInitialJobs * 2)
        {
            _knownJobDisplayNames[jobId] = displayName;
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var runId = Volatile.Read(ref _runId);
                if (string.IsNullOrWhiteSpace(runId))
                {
                    runId = await EnsureRegisteredAsync(
                        forceReRegister: false,
                        failedRunId: null,
                        wakeHeartbeatOnSuccess: false,
                        cancellationToken);

                    if (string.IsNullOrWhiteSpace(runId))
                    {
                        await WaitForWakeOrDelayAsync(_options.RegisterRetryInterval, cancellationToken);
                        continue;
                    }
                }

                DrainWakeSignal();

                var ack = await SendHeartbeatAsync(runId, cancellationToken);
                if (ack is { NeedReRegister: true })
                {
                    _logger.Info("健康监控要求重新注册，正在刷新 RunId: BotId={BotId}", _identity.BotId);
                    Interlocked.CompareExchange(ref _runId, null, runId);

                    var refreshed = await EnsureRegisteredAsync(
                        forceReRegister: true,
                        failedRunId: runId,
                        wakeHeartbeatOnSuccess: false,
                        cancellationToken);

                    if (string.IsNullOrWhiteSpace(refreshed))
                    {
                        await WaitForWakeOrDelayAsync(_options.RegisterRetryInterval, cancellationToken);
                        continue;
                    }
                }

                var interval = TimeSpan.FromSeconds(
                    Math.Max(_options.MinHeartbeatIntervalSeconds, Volatile.Read(ref _heartbeatIntervalSeconds)));
                await WaitForWakeOrDelayAsync(interval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "健康上报心跳循环异常退出: BotId={BotId}", _identity.BotId);
        }
    }

    private async Task EventLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var report in _eventChannel.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await SendReportWithReRegisterAsync(report, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.Warning(
                        ex,
                        "发送健康上报事件失败: Kind={Kind}, Key={Key}, BotId={BotId}",
                        report.Kind,
                        report.Key,
                        _identity.BotId);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "健康上报事件循环异常退出: BotId={BotId}", _identity.BotId);
        }
    }

    private async Task SendReportWithReRegisterAsync(QueuedReport report, CancellationToken cancellationToken)
    {
        var runId = Volatile.Read(ref _runId);
        if (string.IsNullOrWhiteSpace(runId))
        {
            runId = await EnsureRegisteredAsync(
                forceReRegister: false,
                failedRunId: null,
                wakeHeartbeatOnSuccess: true,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(runId))
            {
                _logger.Warning(
                    "健康监控尚未注册，转交本地回退评估并丢弃远端上报: Kind={Kind}, Key={Key}, BotId={BotId}",
                    report.Kind,
                    report.Key,
                    _identity.BotId);
                NotifyReportFallback(report, "HealthMonitor 尚未就绪或注册失败");
                return;
            }
        }

        var (firstAck, firstError) = await SendReportAsync(report, runId, cancellationToken);
        if (firstAck is null)
        {
            NotifyReportFallback(report, firstError);
            return;
        }

        if (!firstAck.NeedReRegister)
        {
            if (!firstAck.Accepted)
            {
                NotifyReportFallback(report, firstAck.Message ?? firstError ?? "HealthMonitor 拒绝接收上报");
            }
            else if (report.Kind == ReportKind.Incident && report.Incident!.Resolved)
            {
                _fallbackSink?.OnIncidentDeliveredToMonitor(
                    _identity.BotId,
                    _identity.Pid,
                    _identity.SystemdUnit,
                    report.Incident);
            }

            return;
        }

        _logger.Info(
            "事件上报收到 NeedReRegister，重注册后重发 1 次: Kind={Kind}, Key={Key}, BotId={BotId}",
            report.Kind,
            report.Key,
            _identity.BotId);

        Interlocked.CompareExchange(ref _runId, null, runId);
        var newRunId = await EnsureRegisteredAsync(
            forceReRegister: true,
            failedRunId: runId,
            wakeHeartbeatOnSuccess: true,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(newRunId))
        {
            NotifyReportFallback(report, "收到 NeedReRegister 后重注册失败");
            return;
        }

        var (secondAck, secondError) = await SendReportAsync(report, newRunId, cancellationToken);
        if (secondAck is null || !secondAck.Accepted)
        {
            NotifyReportFallback(report, secondError ?? secondAck?.Message ?? "重注册后重发失败");
            return;
        }

        if (report.Kind == ReportKind.Incident && report.Incident!.Resolved)
        {
            _fallbackSink?.OnIncidentDeliveredToMonitor(
                _identity.BotId,
                _identity.Pid,
                _identity.SystemdUnit,
                report.Incident);
        }
    }

    private async Task<(HealthAckResponse? Ack, string? ErrorReason)> SendReportAsync(
        QueuedReport report,
        string runId,
        CancellationToken cancellationToken)
    {
        try
        {
            RpcCallResult<HealthAckResponse> result = report.Kind switch
            {
                ReportKind.JobStart => await _client.PostAsync(
                    HealthProtoRoutes.JobStart,
                    report.JobStart! with { RunId = runId },
                    HealthProtoJson.Context.JobStartRequest,
                    HealthProtoJson.Context.HealthAckResponse,
                    cancellationToken),
                ReportKind.JobFinish => await _client.PostAsync(
                    HealthProtoRoutes.JobFinish,
                    report.JobFinish! with { RunId = runId },
                    HealthProtoJson.Context.JobFinishRequest,
                    HealthProtoJson.Context.HealthAckResponse,
                    cancellationToken),
                ReportKind.Incident => await _client.PostAsync(
                    HealthProtoRoutes.Incident,
                    report.Incident! with { RunId = runId },
                    HealthProtoJson.Context.IncidentReportRequest,
                    HealthProtoJson.Context.HealthAckResponse,
                    cancellationToken),
                ReportKind.Panel => await _client.PostAsync(
                    HealthProtoRoutes.Panel,
                    report.Panel! with { RunId = runId },
                    HealthProtoJson.Context.PanelReportRequest,
                    HealthProtoJson.Context.HealthAckResponse,
                    cancellationToken),
                _ => throw new InvalidOperationException($"未知的健康上报类型: {report.Kind}")
            };

            if (!result.IsSuccess)
            {
                var errorReason = FormatHttpError(result.StatusCode, result.ErrorMessage);
                RecordMonitorUnreachable(errorReason);
                _logger.Warning(
                    "健康上报事件返回失败: Kind={Kind}, Key={Key}, StatusCode={StatusCode}, Error={Error}",
                    report.Kind,
                    report.Key,
                    result.StatusCode,
                    result.ErrorMessage ?? "(none)");
                return (null, errorReason);
            }

            RecordMonitorReachable();
            return (result.Body, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordMonitorUnreachable(ex.Message);
            _logger.Warning(
                ex,
                "健康上报事件请求异常: Kind={Kind}, Key={Key}, BotId={BotId}",
                report.Kind,
                report.Key,
                _identity.BotId);
            return (null, ex.Message);
        }
    }

    private void NotifyReportFallback(QueuedReport report, string? failureReason)
    {
        if (_fallbackSink is null)
        {
            return;
        }

        switch (report.Kind)
        {
            case ReportKind.Incident:
                _fallbackSink.OnIncidentFallback(
                    _identity.BotId,
                    _identity.Pid,
                    _identity.SystemdUnit,
                    report.Incident!,
                    HealthFallbackMode.MonitorUnavailableFallback,
                    failureReason);
                break;
            case ReportKind.JobFinish when report.JobFinish is { Success: false, Important: true }:
                _fallbackSink.OnJobFailureFallback(
                    _identity.BotId,
                    _identity.Pid,
                    _identity.SystemdUnit,
                    report.JobFinish,
                    HealthFallbackMode.MonitorUnavailableFallback,
                    failureReason);
                break;
        }
    }

    private async Task<HealthAckResponse?> SendHeartbeatAsync(string runId, CancellationToken cancellationToken)
    {
        try
        {
            var (connectionState, latencyMs) = _stateProvider();
            var threadCount = TryGetThreadCount();

            var request = new HeartbeatRequest
            {
                RunId = runId,
                ConnectionState = HealthProtoLimits.Truncate(
                    string.IsNullOrWhiteSpace(connectionState) ? "Unknown" : connectionState,
                    HealthProtoLimits.MaxKeyLength)!,
                LatencyMs = latencyMs,
                WorkingSetBytes = Environment.WorkingSet,
                GcHeapBytes = GC.GetTotalMemory(forceFullCollection: false),
                ThreadCount = threadCount,
                SentAt = DateTimeOffset.UtcNow,
            };

            var result = await _client.PostAsync(
                HealthProtoRoutes.Heartbeat,
                request,
                HealthProtoJson.Context.HeartbeatRequest,
                HealthProtoJson.Context.HealthAckResponse,
                cancellationToken);

            if (!result.IsSuccess)
            {
                RecordMonitorUnreachable(FormatHttpError(result.StatusCode, result.ErrorMessage));
                _logger.Warning(
                    "发送心跳失败: BotId={BotId}, StatusCode={StatusCode}, Error={Error}",
                    _identity.BotId,
                    result.StatusCode,
                    result.ErrorMessage ?? "(none)");
                return null;
            }

            RecordMonitorReachable();
            return result.Body;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordMonitorUnreachable(ex.Message);
            _logger.Warning(ex, "采集或发送心跳异常: BotId={BotId}", _identity.BotId);
            return null;
        }
    }

    private async Task<string?> EnsureRegisteredAsync(
        bool forceReRegister,
        string? failedRunId,
        bool wakeHeartbeatOnSuccess,
        CancellationToken cancellationToken)
    {
        if (!forceReRegister && Volatile.Read(ref _runId) is { Length: > 0 } existingRunId)
        {
            return existingRunId;
        }

        await _registerLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceReRegister && Volatile.Read(ref _runId) is { Length: > 0 } existingAfterLock)
            {
                return existingAfterLock;
            }

            if (forceReRegister
                && failedRunId is not null
                && Volatile.Read(ref _runId) is { Length: > 0 } currentRunId
                && !string.Equals(currentRunId, failedRunId, StringComparison.Ordinal))
            {
                return currentRunId;
            }

            List<JobRegistrationSpec>? initialJobs;
            lock (_initialJobsLock)
            {
                initialJobs = _initialJobs.Count > 0 ? [.. _initialJobs] : null;
            }

            var request = new BotRegisterRequest
            {
                BotId = _identity.BotId,
                BinName = _identity.BinName,
                Version = _identity.Version,
                StartupId = _identity.StartupId,
                Pid = _identity.Pid,
                StartedAt = _identity.StartedAt,
                SystemdUnit = _identity.SystemdUnit,
                InitialJobs = initialJobs,
            };

            var result = await _client.PostAsync(
                HealthProtoRoutes.Register,
                request,
                HealthProtoJson.Context.BotRegisterRequest,
                HealthProtoJson.Context.BotRegisterResponse,
                cancellationToken);

            if (!result.IsSuccess || result.Body is not { Success: true } body || string.IsNullOrWhiteSpace(body.AllocRunId))
            {
                RecordMonitorUnreachable(
                    result.IsSuccess
                        ? (result.Body?.Warning ?? "注册响应无效")
                        : FormatHttpError(result.StatusCode, result.ErrorMessage));
                _logger.Warning(
                    "向健康监控注册失败: BotId={BotId}, StatusCode={StatusCode}, Error={Error}, Warning={Warning}",
                    _identity.BotId,
                    result.StatusCode,
                    result.ErrorMessage ?? "(none)",
                    result.Body?.Warning ?? "(none)");
                return null;
            }

            var intervalSeconds = Math.Max(
                _options.MinHeartbeatIntervalSeconds,
                body.HeartbeatIntervalSeconds > 0 ? body.HeartbeatIntervalSeconds : 15);

            Volatile.Write(ref _heartbeatIntervalSeconds, intervalSeconds);
            Volatile.Write(ref _runId, body.AllocRunId);
            RecordMonitorReachable();

            if (body.DuplicateConflict)
            {
                _logger.Critical(
                    "健康监控检测到同 BotId 双开冲突: BotId={BotId}, Pid={Pid}, Warning={Warning}",
                    _identity.BotId,
                    _identity.Pid,
                    body.Warning ?? "(none)");
            }
            else if (!string.IsNullOrWhiteSpace(body.Warning))
            {
                _logger.Warning(
                    "健康监控注册返回警告: BotId={BotId}, Warning={Warning}",
                    _identity.BotId,
                    body.Warning);
            }
            else
            {
                _logger.Info(
                    "已向健康监控注册: BotId={BotId}, HeartbeatInterval={Interval}s, HeartbeatTimeout={Timeout}s",
                    _identity.BotId,
                    intervalSeconds,
                    body.HeartbeatTimeoutSeconds);
            }

            if (wakeHeartbeatOnSuccess)
            {
                SignalWake();
            }

            if (forceReRegister)
            {
                ReEnqueueLatestPanels();
            }

            return body.AllocRunId;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordMonitorUnreachable(ex.Message);
            _logger.Warning(ex, "向健康监控注册异常: BotId={BotId}", _identity.BotId);
            return null;
        }
        finally
        {
            _registerLock.Release();
        }
    }

    private async Task SendShutdownAsync(string runId, string? reason, CancellationToken cancellationToken)
    {
        try
        {
            using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            shutdownCts.CancelAfter(_options.ShutdownTimeout);

            var request = new BotShutdownRequest
            {
                RunId = runId,
                Reason = HealthProtoLimits.Truncate(reason, HealthProtoLimits.MaxTitleLength),
                SentAt = DateTimeOffset.UtcNow,
            };

            await _client.PostAsync(
                HealthProtoRoutes.Shutdown,
                request,
                HealthProtoJson.Context.BotShutdownRequest,
                HealthProtoJson.Context.HealthAckResponse,
                shutdownCts.Token);
        }
        catch (Exception ex)
        {
            _logger.Debug("发送优雅停机报备失败（已忽略）: BotId={BotId}, Error={Error}", _identity.BotId, ex.Message);
        }
    }

    private async Task WaitForWakeOrDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        await _wakeSignal.WaitAsync(delay, cancellationToken);
    }

    private void SignalWake()
    {
        if (Volatile.Read(ref _stopState) != 0)
        {
            return;
        }

        try
        {
            if (_wakeSignal.CurrentCount == 0)
            {
                _wakeSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void DrainWakeSignal()
    {
        try
        {
            while (_wakeSignal.Wait(0))
            {
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task AwaitLoopSilentlyAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void DisposeResources()
    {
        _client.Dispose();
        _loopCts.Dispose();
        _registerLock.Dispose();
        _wakeSignal.Dispose();
    }

    private static int TryGetThreadCount()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.Threads.Count;
        }
        catch
        {
            return 0;
        }
    }

    private void RecordMonitorReachable()
    {
        TimeSpan? recoveredAfter = null;
        lock (_reachabilityLock)
        {
            if (_unreachableAlertSent)
            {
                var duration = _unreachableSince is { } since
                    ? _timeProvider.GetUtcNow() - since
                    : TimeSpan.Zero;
                recoveredAfter = duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
            }

            _unreachableSince = null;
            _unreachableAlertSent = false;
            _lastMonitorError = null;
        }

        if (recoveredAfter is { } downtime)
        {
            _fallbackSink?.OnMonitorRecovered(
                _identity.BotId,
                _identity.Pid,
                _identity.SystemdUnit,
                _monitorEndpoint,
                downtime);
        }
    }

    private void RecordMonitorUnreachable(string errorReason)
    {
        if (Volatile.Read(ref _stopState) != 0 || _monitorUnreachableAlertSeconds <= 0)
        {
            return;
        }

        TimeSpan? notifyDuration = null;
        string? latestError = null;

        lock (_reachabilityLock)
        {
            var now = _timeProvider.GetUtcNow();
            _unreachableSince ??= now;
            _lastMonitorError = string.IsNullOrWhiteSpace(errorReason) ? "未知错误" : errorReason.Trim();

            var elapsed = now - _unreachableSince.Value;
            if (!_unreachableAlertSent && elapsed >= TimeSpan.FromSeconds(_monitorUnreachableAlertSeconds))
            {
                _unreachableAlertSent = true;
                notifyDuration = elapsed;
                latestError = _lastMonitorError;
            }
        }

        if (notifyDuration is { } duration)
        {
            _fallbackSink?.OnMonitorUnreachable(
                _identity.BotId,
                _identity.Pid,
                _identity.SystemdUnit,
                _monitorEndpoint,
                duration,
                latestError);
        }
    }

    private static string FormatHttpError(HttpStatusCode? statusCode, string? errorMessage)
    {
        if (statusCode is { } code && !string.IsNullOrWhiteSpace(errorMessage))
        {
            return $"HTTP {(int)code}: {errorMessage.Trim()}";
        }

        if (statusCode is { } codeOnly)
        {
            return $"HTTP {(int)codeOnly}";
        }

        return string.IsNullOrWhiteSpace(errorMessage) ? "网络不可达或超时" : errorMessage.Trim();
    }

    internal static BotIdentity ResolveIdentity(HealthConfig config, HealthReporterOptions? options = null)
    {
        options ??= new HealthReporterOptions();

        var binName = !string.IsNullOrWhiteSpace(options.BinNameOverride)
            ? options.BinNameOverride.Trim()
            : (Assembly.GetEntryAssembly()?.GetName().Name ?? "UnknownBot");

        var botId = !string.IsNullOrWhiteSpace(options.BotIdOverride)
            ? options.BotIdOverride.Trim()
            : (!string.IsNullOrWhiteSpace(config.BotId) ? config.BotId.Trim() : binName);

        var version = !string.IsNullOrWhiteSpace(options.VersionOverride)
            ? options.VersionOverride.Trim()
            : BuildInfo.Commit;

        var startupId = !string.IsNullOrWhiteSpace(options.StartupIdOverride)
            ? options.StartupIdOverride.Trim()
            : NanoId.Generate();

        var pid = options.PidOverride ?? Environment.ProcessId;
        var startedAt = options.StartedAtOverride ?? DateTimeOffset.UtcNow;

        var systemdUnit = !string.IsNullOrWhiteSpace(options.SystemdUnitOverride)
            ? options.SystemdUnitOverride.Trim()
            : (!string.IsNullOrWhiteSpace(config.SystemdUnit)
                ? config.SystemdUnit.Trim()
                : LinuxCgroupProbe.TryGetCurrentSystemdUnit());

        return new BotIdentity(
            BotId: HealthProtoLimits.Truncate(botId, HealthProtoLimits.MaxKeyLength)!,
            BinName: HealthProtoLimits.Truncate(binName, HealthProtoLimits.MaxKeyLength)!,
            Version: HealthProtoLimits.Truncate(version, HealthProtoLimits.MaxKeyLength)!,
            StartupId: HealthProtoLimits.Truncate(startupId, HealthProtoLimits.MaxKeyLength)!,
            Pid: pid,
            StartedAt: startedAt,
            SystemdUnit: HealthProtoLimits.Truncate(systemdUnit, HealthProtoLimits.MaxKeyLength));
    }

    internal readonly record struct BotIdentity(
        string BotId,
        string BinName,
        string Version,
        string StartupId,
        int Pid,
        DateTimeOffset StartedAt,
        string? SystemdUnit);

    private void ReEnqueueLatestPanels()
    {
        if (Volatile.Read(ref _stopState) != 0)
        {
            return;
        }

        List<PanelReportRequest> panels;
        lock (_latestPanelsLock)
        {
            if (_latestPanels.Count == 0)
            {
                return;
            }

            panels = [.. _latestPanels.Values];
        }

        foreach (var panel in panels)
        {
            _eventChannel.Writer.TryWrite(QueuedReport.ForPanel(panel));
        }
    }

    private enum ReportKind
    {
        JobStart,
        JobFinish,
        Incident,
        Panel
    }

    private readonly record struct QueuedReport(
        ReportKind Kind,
        string Key,
        JobStartRequest? JobStart,
        JobFinishRequest? JobFinish,
        IncidentReportRequest? Incident,
        PanelReportRequest? Panel)
    {
        public static QueuedReport ForJobStart(JobStartRequest request) =>
            new(ReportKind.JobStart, request.JobId, request, null, null, null);

        public static QueuedReport ForJobFinish(JobFinishRequest request) =>
            new(ReportKind.JobFinish, request.JobId, null, request, null, null);

        public static QueuedReport ForIncident(IncidentReportRequest request) =>
            new(ReportKind.Incident, request.Category, null, null, request, null);

        public static QueuedReport ForPanel(PanelReportRequest request) =>
            new(ReportKind.Panel, request.PanelId, null, null, null, request);
    }
}
