
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

using Discord;
using Discord.WebSocket;

using Lunarium.Bot.Proto.Health;
using Lunarium.Common.UID;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Models;

namespace Lunarium.Bot.Framework.Health;

public class HealthMonitor : IDisposable, IAsyncDisposable
{
    public record Latency(DateTimeOffset Time, string State, int LatencyMs)
    {
        public override string ToString()
        {
            return $"[{Time:O}] [State: {State}] [Latency: {LatencyMs} ms]";
        }
    }
    public record ConnectState(DateTimeOffset Time, string ConnectEvent, string State, int Latency, Exception? Ex)
    {
        public override string ToString()
        {
            if (Ex is null)
            {
                return $"[{Time:O}] [Event: {ConnectEvent}] [State: {State}] [Latency: {Latency}]";
            }
            return $"[{Time:O}] [Event: {ConnectEvent}] [State: {State}] [Latency: {Latency}] [Exception: {Ex.Message}]";
        }
    }

    private readonly DiscordSocketClient? _discordClient;
    private readonly ILogger _logger;
    private readonly HealthMonitorConfig? _config;
    private readonly HealthConfig? _healthConfig;
    private readonly HealthReporter? _reporter;
    private readonly HealthReporter.BotIdentity? _identity;
    private readonly IHealthFallbackSink? _fallbackSink;
    private readonly CancellationTokenSource _cts;
    private readonly Task? _heartbeatLoopTask;
    private readonly Func<Task> _onConnected;
    private readonly Func<Exception, Task> _onDisconnected;
    private bool _handlersAttached = false;
    private int _disposed;
    // WebSocket 延迟信息队列: 定时查询驱动
    private readonly Queue<Latency> _latencys = new();
    private readonly Lock _latencyLock = new();
    
    // 客户端连接状态信息队列: 连接事件驱动
    private readonly Queue<ConnectState> _connectStates = new();
    private readonly Lock _connectStateLock = new();

    private const int QueueLengthLimit = 96;

    // JSON 序列化选项: 无缩进(即无多余空格/换行), 且不转义非 ASCII 字符
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public HealthMonitor(DiscordSocketClient discordClient, ILogger logger, HealthMonitorConfig config)
        : this(discordClient, logger, legacyConfig: config, healthConfig: null, reporterOptions: null, fallbackSink: null)
    {
    }

    public HealthMonitor(DiscordSocketClient discordClient, ILogger logger, HealthConfig config)
        : this(discordClient, logger, legacyConfig: null, healthConfig: config, reporterOptions: null, fallbackSink: null)
    {
    }

    internal HealthMonitor(
        DiscordSocketClient discordClient,
        ILogger logger,
        HealthConfig config,
        HealthReporterOptions? reporterOptions,
        IHealthFallbackSink? fallbackSink = null)
        : this(discordClient, logger, legacyConfig: null, healthConfig: config, reporterOptions: reporterOptions, fallbackSink: fallbackSink)
    {
    }

    /// <summary>无 Discord 客户端的轻量探针构造函数（如纯后端监控守护进程）。</summary>
    public HealthMonitor(
        ILogger logger,
        HealthConfig config,
        Func<(string ConnectionState, int LatencyMs)> stateProvider)
        : this(
            discordClient: null,
            logger: logger,
            legacyConfig: null,
            healthConfig: config,
            reporterOptions: null,
            fallbackSink: null,
            customStateProvider: stateProvider ?? throw new ArgumentNullException(nameof(stateProvider)))
    {
    }

    internal HealthMonitor(
        ILogger logger,
        HealthConfig config,
        Func<(string ConnectionState, int LatencyMs)> stateProvider,
        HealthReporterOptions? reporterOptions,
        IHealthFallbackSink? fallbackSink = null)
        : this(
            discordClient: null,
            logger: logger,
            legacyConfig: null,
            healthConfig: config,
            reporterOptions: reporterOptions,
            fallbackSink: fallbackSink,
            customStateProvider: stateProvider ?? throw new ArgumentNullException(nameof(stateProvider)))
    {
    }

    private HealthMonitor(
        DiscordSocketClient? discordClient,
        ILogger logger,
        HealthMonitorConfig? legacyConfig,
        HealthConfig? healthConfig,
        HealthReporterOptions? reporterOptions,
        IHealthFallbackSink? fallbackSink,
        Func<(string ConnectionState, int LatencyMs)>? customStateProvider = null)
    {
        _config = legacyConfig;
        _healthConfig = healthConfig;
        _fallbackSink = fallbackSink;
        _discordClient = discordClient;
        _logger = logger.ForContext("HealthMonitoring");
        var stateProvider = customStateProvider ?? CaptureDiscordState;
        if (healthConfig is not null)
        {
            _identity = HealthReporter.ResolveIdentity(healthConfig, reporterOptions);
            _logger.Info(
                "健康监控配置: Monitor 上报 {Enabled} -> {Host}:{Port}",
                healthConfig.Enabled, healthConfig.Host, healthConfig.Port);

            if (healthConfig.Enabled)
            {
                _reporter = new HealthReporter(healthConfig, _logger, stateProvider, reporterOptions, _fallbackSink);
            }
        }
        else if (legacyConfig is not null)
        {
            _logger.Info(
                "健康监控配置: HTTP 服务 {HttpEnabled} (端口 {HttpPort}), 心跳上报 {HeartbeatEnabled} -> {HeartbeatTarget}",
                legacyConfig.EnableHttpServer, legacyConfig.HttpPort, legacyConfig.EnableHeartbeat, legacyConfig.HeartbeatTarget);
        }
        _cts = new CancellationTokenSource();
        if (_discordClient is not null)
        {
            _heartbeatLoopTask = Task.Run(() => HeartbeatLoop(_cts.Token), _cts.Token);
        }
        _onConnected = () =>
        {
            ConnectEventHandler("Connected");
            return Task.CompletedTask;
        };

        _onDisconnected = (ex) =>
        {
            ConnectEventHandler("Disconnected", ex);
            return Task.CompletedTask;
        };
    }

    /// <summary>启动向 <c>Lunarium.Bot.HealthMonitor</c> 的后台上报循环（未启用时为空操作，幂等）。</summary>
    public void StartReporting()
    {
        _reporter?.Start();
    }

    /// <summary>优雅停止向 <c>Lunarium.Bot.HealthMonitor</c> 的上报并发送停机报备（未启用时为空操作）。</summary>
    public Task StopReportingAsync(string? reason = null, CancellationToken cancellationToken = default)
    {
        return _reporter is null ? Task.CompletedTask : _reporter.StopAsync(reason, cancellationToken);
    }

    /// <summary>向 <c>Lunarium.Bot.HealthMonitor</c> 注册非 <see cref="LunariumScheduler"/> 驱动的初始周期任务清单。</summary>
    public void RegisterJobs(IEnumerable<JobRegistrationSpec> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        _reporter?.RegisterInitialJobs(jobs);
    }

    /// <summary>从 <see cref="LunariumScheduler"/> 采集全部已注册任务作为注册时的 <c>InitialJobs</c>。</summary>
    public void RegisterScheduledJobs(LunariumScheduler scheduler, TimeSpan? defaultGracePeriod = null)
    {
        ArgumentNullException.ThrowIfNull(scheduler);

        if (_reporter is null)
        {
            return;
        }

        var graceSeconds = ClampGraceSeconds(defaultGracePeriod ?? TimeSpan.FromMinutes(2));
        var specs = scheduler.GetJobs()
            .Select(job => new JobRegistrationSpec
            {
                JobId = job.Name,
                DisplayName = job.Name,
                NextExpectedStartAt = job.NextRun,
                GracePeriodSeconds = graceSeconds,
            })
            .ToList();

        _reporter.RegisterInitialJobs(specs);
    }

    /// <summary>以托管方式执行任务并自动上报开始/结束事件（异常原样重抛，绝不吞掉业务异常）。</summary>
    public async Task RunJobAsync(
        string jobId,
        Func<HealthJobContext, Task> action,
        HealthJobOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(action);

        await RunJobAsync<object?>(
            jobId,
            async ctx =>
            {
                await action(ctx);
                return null;
            },
            options,
            cancellationToken);
    }

    /// <summary>以托管方式执行带返回值的任务并自动上报开始/结束事件（异常原样重抛，绝不吞掉业务异常）。</summary>
    public async Task<T> RunJobAsync<T>(
        string jobId,
        Func<HealthJobContext, Task<T>> action,
        HealthJobOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(action);

        var startedAt = DateTimeOffset.UtcNow;
        if (_reporter is null)
        {
            var noopContext = CreateJobContext(jobId, string.Empty, startedAt, options);
            var localStopwatch = Stopwatch.StartNew();
            try
            {
                var result = await action(noopContext);
                if (noopContext.IsFailed
                    && noopContext.IsImportant
                    && _fallbackSink is not null
                    && _healthConfig is { Fallback.Enabled: true }
                    && _identity is { } identity)
                {
                    localStopwatch.Stop();
                    var finish = new JobFinishRequest
                    {
                        RunId = string.Empty,
                        JobId = HealthProtoLimits.Truncate(jobId.Trim(), HealthProtoLimits.MaxKeyLength)!,
                        ExecId = string.Empty,
                        FinishedAt = DateTimeOffset.UtcNow,
                        DurationMs = Math.Max(0, localStopwatch.ElapsedMilliseconds),
                        Success = false,
                        Important = true,
                        FormatInfo = HealthProtoLimits.Truncate(noopContext.Summary, HealthProtoLimits.MaxFormatInfoLength),
                        ErrorMessage = HealthProtoLimits.Truncate(noopContext.FailureMessage, HealthProtoLimits.MaxDetailLength),
                    };
                    _fallbackSink.OnJobFailureFallback(
                        identity.BotId,
                        identity.Pid,
                        identity.SystemdUnit,
                        finish,
                        HealthFallbackMode.DirectLocal,
                        failureReason: null);
                }

                return result;
            }
            catch (Exception ex) when (noopContext.IsImportant && _fallbackSink is not null && _healthConfig is { Fallback.Enabled: true } && _identity is { } identity)
            {
                localStopwatch.Stop();
                var finish = new JobFinishRequest
                {
                    RunId = string.Empty,
                    JobId = HealthProtoLimits.Truncate(jobId.Trim(), HealthProtoLimits.MaxKeyLength)!,
                    ExecId = string.Empty,
                    FinishedAt = DateTimeOffset.UtcNow,
                    DurationMs = Math.Max(0, localStopwatch.ElapsedMilliseconds),
                    Success = false,
                    Important = true,
                    FormatInfo = HealthProtoLimits.Truncate(noopContext.Summary, HealthProtoLimits.MaxFormatInfoLength),
                    ErrorMessage = HealthProtoLimits.Truncate($"{ex.GetType().Name}: {ex.Message}", HealthProtoLimits.MaxDetailLength),
                };
                _fallbackSink.OnJobFailureFallback(
                    identity.BotId,
                    identity.Pid,
                    identity.SystemdUnit,
                    finish,
                    HealthFallbackMode.DirectLocal,
                    failureReason: null);
                throw;
            }
        }

        var execId = NanoId.Generate();
        var graceSeconds = ClampGraceSeconds(options?.GracePeriod ?? TimeSpan.FromMinutes(2));
        DateTimeOffset? deadlineAt = options?.Timeout is { } timeout ? startedAt + timeout : null;
        var context = CreateJobContext(jobId, execId, startedAt, options);

        _reporter.EnqueueJobStart(
            jobId,
            execId,
            startedAt,
            displayName: options?.DisplayName,
            deadlineAt: deadlineAt,
            gracePeriodSeconds: graceSeconds,
            startMessage: options?.StartMessage);

        var stopwatch = Stopwatch.StartNew();
        var success = false;
        string? errorMessage = null;

        try
        {
            var result = await action(context);
            if (context.IsFailed)
            {
                success = false;
                errorMessage = context.FailureMessage;
            }
            else
            {
                success = true;
            }

            return result;
        }
        catch (Exception ex)
        {
            errorMessage = $"{ex.GetType().Name}: {ex.Message}";
            throw;
        }
        finally
        {
            stopwatch.Stop();
            _reporter.EnqueueJobFinish(
                jobId,
                execId,
                DateTimeOffset.UtcNow,
                stopwatch.ElapsedMilliseconds,
                success,
                context.IsImportant && !success,
                formatInfo: context.Summary,
                errorMessage: errorMessage,
                nextExpectedStartAt: context.NextExpectedStartAt,
                gracePeriodSeconds: graceSeconds);
        }
    }

    /// <summary>配合 <see cref="LunariumScheduler"/> 执行异步任务，自动读取任务名与下次执行时间。</summary>
    public async Task RunScheduledJobAsync(
        LunariumScheduler scheduler,
        Func<HealthJobContext, Task> action,
        HealthJobOptions? options = null,
        string? fallbackJobId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(action);

        await RunScheduledJobAsync<object?>(
            scheduler,
            async ctx =>
            {
                await action(ctx);
                return null;
            },
            options,
            fallbackJobId,
            cancellationToken);
    }

    /// <summary>配合 <see cref="LunariumScheduler"/> 执行带返回值的异步任务，自动读取任务名与下次执行时间。</summary>
    public async Task<T> RunScheduledJobAsync<T>(
        LunariumScheduler scheduler,
        Func<HealthJobContext, Task<T>> action,
        HealthJobOptions? options = null,
        string? fallbackJobId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(action);

        var currentCtx = JobExecutionContext.Current;
        var jobId = !string.IsNullOrWhiteSpace(currentCtx?.Name)
            ? currentCtx.Name
            : (!string.IsNullOrWhiteSpace(fallbackJobId)
                ? fallbackJobId.Trim()
                : throw new ArgumentException(
                    "无法从 JobExecutionContext.Current 获取任务名，请在调度器外调用时提供 fallbackJobId。",
                    nameof(fallbackJobId)));

        return await RunJobAsync(
            jobId,
            async ctx =>
            {
                try
                {
                    return await action(ctx);
                }
                finally
                {
                    if (!ctx.HasExplicitNextExpectedStart)
                    {
                        var nextRun = scheduler.GetJob(jobId)?.NextRun ?? currentCtx?.Job.NextRun;
                        ctx.SetNextExpectedStart(nextRun);
                    }
                }
            },
            options,
            cancellationToken);
    }

    /// <summary>上报非 Job 类运行期事件或故障（未启用 Monitor 且未启用本地回退时为空操作）。</summary>
    public void ReportIncident(
        string category,
        IncidentSeverity severity,
        string title,
        string? detail = null,
        string? dedupeKey = null)
    {
        if (_reporter is not null)
        {
            _reporter.EnqueueIncident(category, severity, title, detail, dedupeKey, resolved: false);
            return;
        }

        TryEmitDirectIncident(category, severity, title, detail, dedupeKey, resolved: false);
    }

    /// <summary>标记此前通过 <paramref name="dedupeKey"/> 上报的运行期故障已恢复（未启用 Monitor 且未启用本地回退时为空操作）。</summary>
    public void ResolveIncident(
        string category,
        string dedupeKey,
        string title,
        string? detail = null)
    {
        if (_reporter is not null)
        {
            _reporter.EnqueueIncident(category, IncidentSeverity.Info, title, detail, dedupeKey, resolved: true);
            return;
        }

        TryEmitDirectIncident(category, IncidentSeverity.Info, title, detail, dedupeKey, resolved: true);
    }

    private void TryEmitDirectIncident(
        string category,
        IncidentSeverity severity,
        string title,
        string? detail,
        string? dedupeKey,
        bool resolved)
    {
        if (_fallbackSink is null
            || _healthConfig is not { Fallback.Enabled: true }
            || _identity is not { } identity
            || string.IsNullOrWhiteSpace(category)
            || string.IsNullOrWhiteSpace(title))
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
            OccurredAt = DateTimeOffset.UtcNow,
        };

        _fallbackSink.OnIncidentFallback(
            identity.BotId,
            identity.Pid,
            identity.SystemdUnit,
            payload,
            HealthFallbackMode.DirectLocal,
            failureReason: null);
    }

    /// <summary>上报通用附属监控面板快照（未启用 Monitor 时为空操作；Monitor 重启重注册后自动重发最新快照）。</summary>
    public void ReportPanel(
        string panelId,
        string title,
        PanelStatusLevel statusLevel,
        string? description = null,
        IReadOnlyList<PanelFieldSpec>? fields = null,
        DateTimeOffset? updatedAt = null)
    {
        _reporter?.EnqueuePanel(panelId, title, statusLevel, description, fields, updatedAt);
    }

    public void AddConnectEventHandler()
    {
        if (_discordClient is null)
        {
            _reporter?.Start();
            return;
        }

        if (_handlersAttached) return;
        try
        {
            _handlersAttached = true;
            _discordClient.Connected += _onConnected;
            _discordClient.Disconnected += _onDisconnected;
            _reporter?.Start();
            _logger.Info("✅ 连接事件处理方法已添加");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ 连接事件处理方法添加失败, 正在执行清理...");
            throw;
        }
    }

    public void RemoveConnectEventHandler()
    {
        if (!_handlersAttached || _discordClient is null) return;
        try
        {
            if (_onConnected != null)
                _discordClient.Connected -= _onConnected;
            if (_onDisconnected != null)
                _discordClient.Disconnected -= _onDisconnected;
            _logger.Info("✅ 连接事件处理方法已移除");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ 连接事件处理方法移除失败");
            throw;
        }
        finally
        {
            _handlersAttached = false;
        }
    }

    public IReadOnlyList<string> GetLatencyLogs(int sampleCount = 5, int windowSize = 32)
    {
        try
        {
            VerifyArgument(sampleCount, windowSize);

            var result = UniformSample<Latency>(GetLatencies(windowSize), sampleCount);

            return result.Select(x => x.ToString()).ToList();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "GetLatencys Failed");
            return [$"GetLatencys Failed: {ex.Message}"];
        }
    }

    public IReadOnlyList<string> GetConnectStateLogs(int sampleCount = 5, int windowSize = 32)
    {
        try
        {
            VerifyArgument(sampleCount, windowSize);

            var result = UniformSample<ConnectState>(GetContentStatus(windowSize), sampleCount);

            return result.Select(x => x.ToString()).ToList();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "GetConnectStates Failed");
            return [$"GetConnectStates Failed: {ex.Message}"];
        }
    }

    private static void VerifyArgument(int sampleCount, int windowSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(windowSize, QueueLengthLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleCount, windowSize);
    }

    /// <summary>
    /// 从 <paramref name="items"/> 中均匀选取 <paramref name="count"/> 个元素。
    /// 元素不足时返回全部; <paramref name="count"/> 小于等于 0 时返回空数组。
    /// </summary>
    private static T[] UniformSample<T>(T[] items, int count)
    {
        if (count <= 0 || items.Length == 0) return Array.Empty<T>();
        if (items.Length <= count) return items;

        var result = new T[count];
        if (count == 1)
        {
            result[0] = items[items.Length - 1];
            return result;
        }

        for (var i = 0; i < count; i++)
        {
            var index = (int)Math.Round(i * (items.Length - 1) / (double)(count - 1));
            result[i] = items[index];
        }
        return result;
    }

    private Latency[] GetLatencies(int count)
    {
        lock (_latencyLock)
        {
            return _latencys.TakeLast(count).ToArray();
        }
    }

    private ConnectState[] GetContentStatus(int count)
    {
        lock (_connectStateLock)
        {
            return _connectStates.TakeLast(count).ToArray();
        }
    }

    private void ConnectEventHandler(string connectEvent, Exception? exception = null)
    {
        if (_discordClient is null)
        {
            return;
        }

        try
        {
            var status = _discordClient.ConnectionState switch
            {
                ConnectionState.Connected => "Connected",
                ConnectionState.Connecting => "Connecting",
                ConnectionState.Disconnected => "Disconnected",
                ConnectionState.Disconnecting => "Disconnecting",
                _ => "Unknow State"
            };

            var entry = new ConnectState(DateTimeOffset.Now, connectEvent, status, _discordClient.Latency, exception);


            lock (_connectStateLock)
            {
                if (_connectStates.Count >= QueueLengthLimit)
                {
                    _connectStates.Dequeue();
                }
                _connectStates.Enqueue(entry);
            }

            _logger.Debug("{entry}", entry);
            
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ <LoopTask>: ConnectEventHandler Exception");
        }
    }

    private async Task HeartbeatLoop(CancellationToken cancellationToken)
    {
        if (_discordClient is null)
        {
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var status = _discordClient.ConnectionState switch
                {
                    ConnectionState.Connected => "Connected",
                    ConnectionState.Connecting => "Connecting",
                    ConnectionState.Disconnected => "Disconnected",
                    ConnectionState.Disconnecting => "Disconnecting",
                    _ => "Unknow State"
                };

                var entry = new Latency(DateTimeOffset.Now, status, _discordClient.Latency);

                lock (_latencyLock)
                {
                    if (_latencys.Count >= QueueLengthLimit)
                    {
                        _latencys.Dequeue();
                    }
                    _latencys.Enqueue(entry);
                }

                _logger.Debug("{entry}", entry);

                await Task.Delay(30000, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.Info("✅ HeartbeatLoop 已根据关闭请求正常停止。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "❌ <LoopTask>: HeartbeatLoop Exception");
        }
    }
    
    private (string ConnectionState, int LatencyMs) CaptureDiscordState()
    {
        if (_discordClient is null)
        {
            return ("Unknown", 0);
        }

        var status = _discordClient.ConnectionState switch
        {
            ConnectionState.Connected => "Connected",
            ConnectionState.Connecting => "Connecting",
            ConnectionState.Disconnected => "Disconnected",
            ConnectionState.Disconnecting => "Disconnecting",
            _ => "Unknown"
        };

        return (status, _discordClient.Latency);
    }

    private static HealthJobContext CreateJobContext(
        string jobId,
        string execId,
        DateTimeOffset startedAt,
        HealthJobOptions? options)
    {
        return new HealthJobContext(
            jobId,
            execId,
            startedAt,
            summary: null,
            isImportant: options?.ImportantOnFailure ?? false,
            nextExpectedStartAt: options?.NextExpectedStartAt,
            hasExplicitNextExpectedStart: options?.NextExpectedStartAt is not null);
    }

    private static int ClampGraceSeconds(TimeSpan gracePeriod)
    {
        if (gracePeriod <= TimeSpan.Zero)
        {
            return 0;
        }

        return (int)Math.Clamp(Math.Ceiling(gracePeriod.TotalSeconds), 0, int.MaxValue);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        RemoveConnectEventHandler();

        if (_reporter is not null)
        {
            try
            {
                Task.Run(() => _reporter.StopAsync("Disposing")).Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }

        _cts?.Cancel();
        try
        {
            _heartbeatLoopTask?.Wait(TimeSpan.FromSeconds(60));
        }
        catch { }
        _cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        RemoveConnectEventHandler();

        if (_reporter is not null)
        {
            await _reporter.DisposeAsync();
        }

        _cts.Cancel();
        if (_heartbeatLoopTask is not null)
        {
            try
            {
                await _heartbeatLoopTask.WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch
            {
            }
        }
        _cts.Dispose();
    }
}
