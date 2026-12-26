using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Collections;
using Lunarium.Common.Storage;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.Registry;

/// <summary>需要进入离线探查的候选 Bot（由巡检第一阶段采集，锁外探查后凭 <see cref="Generation"/> 原子提交）。</summary>
internal sealed record OfflineEvaluationCandidate(
    string BotId,
    string BinName,
    string? SystemdUnit,
    int Pid,
    long Generation,
    DateTimeOffset? LastHeartbeatAt,
    string Reason);

/// <summary>待派发的告警条目（含采集时刻的静音状态，锁外异步投递）。</summary>
internal sealed record PendingAlert(MonitorAlertEvent Alert, bool IsMuted);

/// <summary>巡检第一阶段输出：已提交的 Job 告警与待探查的离线候选。</summary>
internal sealed record EvaluationScanResult(
    List<PendingAlert> JobAlerts,
    List<OfflineEvaluationCandidate> OfflineCandidates,
    HashSet<string> DirtyBotIds,
    bool SystemDirty);

/// <summary>
/// 被监控 Bot 注册表与核心状态机：
/// 负责 4 分支注册判定、PID 双开检测、<c>RunId</c> 映射、Job/Incident 环形缓冲、告警去重与 <c>DocumentStore</c> 持久化。
/// </summary>
public sealed class BotRegistryService
{
    private const int MinStartupGraceSeconds = 45;

    private readonly ILogger _logger;
    private readonly DocumentStore<MonitorRegistryDocument> _store;
    private readonly MonitorOptions _options;
    private readonly IProcessLivenessChecker _livenessChecker;
    private readonly IAlertSink _alertSink;
    private readonly IDashboardNotifier _dashboardNotifier;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();

    private readonly Dictionary<string, BotState> _bots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _runIdToBotId = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, GuildDashboardBinding> _guildDashboards = [];

    public BotRegistryService(
        ILogger logger,
        DocumentStore<MonitorRegistryDocument> store,
        MonitorOptions options,
        IProcessLivenessChecker livenessChecker,
        IAlertSink alertSink,
        IDashboardNotifier dashboardNotifier,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(livenessChecker);
        ArgumentNullException.ThrowIfNull(alertSink);
        ArgumentNullException.ThrowIfNull(dashboardNotifier);

        _logger = logger.ForContext("BotRegistry");
        _store = store;
        _options = options;
        _livenessChecker = livenessChecker;
        _alertSink = alertSink;
        _dashboardNotifier = dashboardNotifier;
        _timeProvider = timeProvider ?? TimeProvider.System;

        LoadFromStore();
    }

    /// <summary>处理 <c>POST /api/health/register</c>（4 分支判定：首次发现 / 同进程续接 / 正常重启 / 双开冲突）。</summary>
    public async Task<BotRegisterResponse> HandleRegisterAsync(
        BotRegisterRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _timeProvider.GetUtcNow();
        var botId = HealthProtoLimits.Truncate(request.BotId.Trim(), HealthProtoLimits.MaxKeyLength)!;
        var binName = HealthProtoLimits.Truncate(request.BinName.Trim(), HealthProtoLimits.MaxKeyLength)!;
        var version = HealthProtoLimits.Truncate(request.Version.Trim(), HealthProtoLimits.MaxKeyLength)!;
        var startupId = HealthProtoLimits.Truncate(request.StartupId.Trim(), HealthProtoLimits.MaxKeyLength)!;
        var systemdUnit = HealthProtoLimits.Truncate(
            string.IsNullOrWhiteSpace(request.SystemdUnit) ? null : request.SystemdUnit.Trim(),
            HealthProtoLimits.MaxKeyLength);
        var initialJobs = SanitizeInitialJobs(request.InitialJobs);

        // 先在锁外判断是否需要检测旧 PID 存活，避免在锁内读取 /proc。
        int? oldPidToCheck = null;
        string oldBinNameToCheck = string.Empty;
        lock (_lock)
        {
            if (_bots.TryGetValue(botId, out var existing)
                && !string.Equals(existing.StartupId, startupId, StringComparison.Ordinal)
                && !existing.ExplicitShutdown
                && existing.Status is not (BotHealthStatus.Restarting or BotHealthStatus.Stopped)
                && !string.IsNullOrEmpty(existing.StartupId)
                && existing.LastPid > 0
                && existing.LastPid != request.Pid)
            {
                oldPidToCheck = existing.LastPid;
                oldBinNameToCheck = existing.BinName;
            }
        }

        var oldProcessStillAlive = oldPidToCheck is { } oldPid
            && _livenessChecker.IsSameProcessAlive(oldPid, oldBinNameToCheck);

        BotRegisterResponse response;
        List<PendingAlert> pendingAlerts = [];
        var shouldFlush = false;
        var markDirty = false;

        lock (_lock)
        {
            if (!_bots.TryGetValue(botId, out var state))
            {
                // 分支 1：首次发现
                var runId = AllocateRunId();
                state = new BotState(
                    botId,
                    _options.JobHistoryCapacity,
                    _options.IncidentHistoryCapacity)
                {
                    BinName = binName,
                    Version = version,
                    StartupId = startupId,
                    LastPid = request.Pid,
                    StartedAt = request.StartedAt,
                    SystemdUnit = systemdUnit,
                    ActiveRunId = runId,
                    LastHeartbeatAt = now,
                    Status = BotHealthStatus.Online,
                };
                ApplyInitialJobs(state, initialJobs, resetRuntimeState: false);

                _bots[botId] = state;
                _runIdToBotId[runId] = botId;
                PersistSnapshotLocked();
                shouldFlush = true;
                markDirty = true;

                _logger.Info(
                    "首次发现并注册 Bot: BotId={BotId}, BinName={BinName}, Version={Version}, Pid={Pid}, Unit={Unit}",
                    botId, binName, version, request.Pid, systemdUnit ?? "(none)");

                response = new BotRegisterResponse
                {
                    Success = true,
                    AllocRunId = runId,
                    HeartbeatIntervalSeconds = _options.HeartbeatIntervalSeconds,
                    HeartbeatTimeoutSeconds = _options.HeartbeatTimeoutSeconds,
                };
            }
            else if (string.Equals(state.StartupId, startupId, StringComparison.Ordinal))
            {
                // 分支 2：同进程续接（不计重启、不发告警）
                ReplaceActiveRunIdLocked(state, out var runId);
                state.BinName = binName;
                state.Version = version;
                state.LastPid = request.Pid;
                state.StartedAt = request.StartedAt;
                state.SystemdUnit = systemdUnit ?? state.SystemdUnit;
                state.LastHeartbeatAt = now;
                state.StartupGraceUntil = null;
                state.RestartGraceUntil = null;
                state.ExplicitShutdown = false;
                state.OfflineAlerted = false;
                state.OfflineSince = null;
                state.DuplicateConflictWarning = null;
                state.ConflictAlerted = false;
                state.LastConflictAlertAt = null;
                state.Generation++;

                ApplyInitialJobs(state, initialJobs, resetRuntimeState: false);
                RecomputeActiveStatusLocked(state);
                PersistSnapshotLocked();
                markDirty = true;

                _logger.Info(
                    "同进程续接注册（不计重启）: BotId={BotId}, StartupId={StartupId}, Pid={Pid}",
                    botId, startupId, request.Pid);

                response = new BotRegisterResponse
                {
                    Success = true,
                    AllocRunId = runId,
                    HeartbeatIntervalSeconds = _options.HeartbeatIntervalSeconds,
                    HeartbeatTimeoutSeconds = _options.HeartbeatTimeoutSeconds,
                };
            }
            else if (state.ExplicitShutdown
                || state.Status is BotHealthStatus.Restarting or BotHealthStatus.Stopped
                || string.IsNullOrEmpty(state.StartupId)
                || state.LastPid <= 0
                || state.LastPid == request.Pid
                || !oldProcessStillAlive)
            {
                // 分支 3：正常重启
                var wasOfflineAlerted = state.Status == BotHealthStatus.Offline && state.OfflineAlerted;
                var downtime = wasOfflineAlerted && state.OfflineSince is { } offlineSince
                    ? now - offlineSince
                    : (TimeSpan?)null;

                ReplaceActiveRunIdLocked(state, out var runId);
                state.BinName = binName;
                state.Version = version;
                state.StartupId = startupId;
                state.LastPid = request.Pid;
                state.StartedAt = request.StartedAt;
                state.SystemdUnit = systemdUnit ?? state.SystemdUnit;
                state.LastHeartbeatAt = now;
                state.RestartCount++;
                state.ExplicitShutdown = false;
                state.StartupGraceUntil = null;
                state.RestartGraceUntil = null;
                state.OfflineAlerted = false;
                state.OfflineSince = null;
                state.DuplicateConflictWarning = null;
                state.ConflictAlerted = false;
                state.LastConflictAlertAt = null;
                state.ActiveIncidents.Clear();
                state.Generation++;

                ApplyInitialJobs(state, initialJobs, resetRuntimeState: true);
                state.Status = BotHealthStatus.Online;
                PersistSnapshotLocked();
                shouldFlush = true;
                markDirty = true;

                _logger.Info(
                    "检测到 Bot 正常重启: BotId={BotId}, Version={Version}, Pid={Pid}, RestartCount={RestartCount}",
                    botId, version, request.Pid, state.RestartCount);

                if (wasOfflineAlerted)
                {
                    pendingAlerts.Add(CreatePendingAlert(
                        state,
                        MonitorAlertKind.BotRecovered,
                        IncidentSeverity.Info,
                        isRecovery: true,
                        title: $"{botId} 已重启并恢复在线",
                        detail: $"**版本**: `{version}`",
                        occurredAt: now,
                        downtimeDuration: downtime));
                }

                response = new BotRegisterResponse
                {
                    Success = true,
                    AllocRunId = runId,
                    HeartbeatIntervalSeconds = _options.HeartbeatIntervalSeconds,
                    HeartbeatTimeoutSeconds = _options.HeartbeatTimeoutSeconds,
                };
            }
            else
            {
                // 分支 4：双开冲突（旧 PID 仍存活且 StartupId 不同）
                var warning = $"检测到同 BotId 双开冲突：原 PID={state.LastPid} 仍存活，新请求 PID={request.Pid}";
                state.Status = BotHealthStatus.DuplicateConflict;
                state.DuplicateConflictWarning = warning;
                state.Generation++;
                PersistSnapshotLocked();
                shouldFlush = true;
                markDirty = true;

                var cooldown = TimeSpan.FromMinutes(_options.IncidentDedupeMinutes);
                var shouldAlert = !state.ConflictAlerted
                    || (state.LastConflictAlertAt is { } lastAlert && now - lastAlert >= cooldown);

                if (shouldAlert)
                {
                    state.ConflictAlerted = true;
                    state.LastConflictAlertAt = now;
                    pendingAlerts.Add(CreatePendingAlert(
                        state,
                        MonitorAlertKind.DuplicateBotConflict,
                        IncidentSeverity.Critical,
                        isRecovery: false,
                        title: $"{botId} 检测到双开冲突",
                        detail: $"**原 PID**: `{state.LastPid}`（仍存活）\n**新请求 PID**: `{request.Pid}`",
                        occurredAt: now));
                }

                _logger.Critical(
                    "检测到同 BotId 双开冲突: BotId={BotId}, ExistingPid={ExistingPid}, IncomingPid={IncomingPid}",
                    botId, state.LastPid, request.Pid);

                response = new BotRegisterResponse
                {
                    Success = false,
                    AllocRunId = string.Empty,
                    HeartbeatIntervalSeconds = _options.HeartbeatIntervalSeconds,
                    HeartbeatTimeoutSeconds = _options.HeartbeatTimeoutSeconds,
                    DuplicateConflict = true,
                    Warning = warning,
                };
            }
        }

        if (shouldFlush)
        {
            await FlushSafeAsync();
        }

        if (markDirty)
        {
            _dashboardNotifier.MarkBotDirty(botId);
            _dashboardNotifier.MarkSystemDirty();
        }

        await DispatchAlertsAsync(pendingAlerts, cancellationToken);
        return response;
    }

    /// <summary>处理 <c>POST /api/health/heartbeat</c>。</summary>
    public async Task<HealthAckResponse> HandleHeartbeatAsync(
        HeartbeatRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _timeProvider.GetUtcNow();
        var pendingAlerts = new List<PendingAlert>();
        string? dirtyBotId = null;
        var statusChanged = false;

        lock (_lock)
        {
            if (!TryGetBotByRunIdLocked(request.RunId, out var state))
            {
                return new HealthAckResponse
                {
                    Accepted = false,
                    NeedReRegister = true,
                    Message = "RunId 已失效，请重新注册。",
                };
            }

            var previousConnection = state.LatestHeartbeat?.ConnectionState;
            var previousStatus = state.Status;
            var connectionState = HealthProtoLimits.Truncate(request.ConnectionState.Trim(), HealthProtoLimits.MaxKeyLength)!;

            state.LatestHeartbeat = new HeartbeatSnapshot(
                connectionState,
                request.LatencyMs,
                request.WorkingSetBytes,
                request.GcHeapBytes,
                request.ThreadCount,
                request.SentAt,
                now);
            state.LastHeartbeatAt = now;
            state.StartupGraceUntil = null;
            state.RestartGraceUntil = null;
            state.ExplicitShutdown = false;
            state.Generation++;

            var wasOfflineOrStopped = previousStatus is BotHealthStatus.Offline or BotHealthStatus.Stopped;
            if (wasOfflineOrStopped)
            {
                var downtime = state.OfflineSince is { } offlineSince ? now - offlineSince : (TimeSpan?)null;
                var shouldNotifyRecovery = state.OfflineAlerted || previousStatus == BotHealthStatus.Stopped;

                state.OfflineAlerted = false;
                state.OfflineSince = null;
                RecomputeActiveStatusLocked(state);

                if (shouldNotifyRecovery)
                {
                    pendingAlerts.Add(CreatePendingAlert(
                        state,
                        MonitorAlertKind.BotRecovered,
                        IncidentSeverity.Info,
                        isRecovery: true,
                        title: $"{state.BotId} 心跳已恢复",
                        detail: $"**网关状态**: `{connectionState}`\n**延迟**: `{request.LatencyMs} ms`",
                        occurredAt: now,
                        downtimeDuration: downtime));
                }
            }
            else if (previousStatus != BotHealthStatus.DuplicateConflict)
            {
                RecomputeActiveStatusLocked(state);
            }

            statusChanged = state.Status != previousStatus;
            if (statusChanged || !string.Equals(previousConnection, connectionState, StringComparison.Ordinal))
            {
                dirtyBotId = state.BotId;
                PersistSnapshotLocked();
            }
        }

        if (dirtyBotId is not null)
        {
            _dashboardNotifier.MarkBotDirty(dirtyBotId);
            if (statusChanged)
            {
                _dashboardNotifier.MarkSystemDirty();
            }
        }

        await DispatchAlertsAsync(pendingAlerts, cancellationToken);
        return new HealthAckResponse { Accepted = true };
    }

    /// <summary>处理 <c>POST /api/health/job/start</c>。</summary>
    public async Task<HealthAckResponse> HandleJobStartAsync(
        JobStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _timeProvider.GetUtcNow();
        var pendingAlerts = new List<PendingAlert>();
        string? dirtyBotId = null;

        lock (_lock)
        {
            if (!TryGetBotByRunIdLocked(request.RunId, out var state))
            {
                return new HealthAckResponse
                {
                    Accepted = false,
                    NeedReRegister = true,
                    Message = "RunId 已失效，请重新注册。",
                };
            }

            var previousStatus = state.Status;
            var missedRecovered = false;
            var jobId = HealthProtoLimits.Truncate(request.JobId.Trim(), HealthProtoLimits.MaxKeyLength)!;
            var execId = HealthProtoLimits.Truncate(request.ExecId.Trim(), HealthProtoLimits.MaxKeyLength)!;
            var displayName = HealthProtoLimits.Truncate(
                string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
                HealthProtoLimits.MaxKeyLength);

            var job = GetOrCreateJobLocked(state, jobId, displayName);
            job.IsExecuting = true;
            job.CurrentExecId = execId;
            job.CurrentStartedAt = request.StartedAt;
            job.CurrentDeadlineAt = request.DeadlineAt;
            job.GracePeriodSeconds = Math.Max(0, request.GracePeriodSeconds);
            job.StuckAlerted = false;

            if (job.MissedAlerted)
            {
                job.MissedAlerted = false;
                missedRecovered = true;
                pendingAlerts.Add(CreatePendingAlert(
                    state,
                    MonitorAlertKind.JobMissedRecovered,
                    IncidentSeverity.Info,
                    isRecovery: true,
                    title: $"{state.BotId} 任务 [{job.DisplayName}] 已恢复调度",
                    detail: $"**ExecId**: `{execId}`",
                    occurredAt: now));
            }

            if (state.Status != BotHealthStatus.DuplicateConflict)
            {
                RecomputeActiveStatusLocked(state);
            }

            // 常规瞬时任务开始不标脏，避免高频巡检在 Start/Finish 之间额外触发 PATCH。
            if (missedRecovered || state.Status != previousStatus)
            {
                dirtyBotId = state.BotId;
            }
        }

        if (dirtyBotId is not null)
        {
            _dashboardNotifier.MarkBotDirty(dirtyBotId);
        }

        await DispatchAlertsAsync(pendingAlerts, cancellationToken);
        return new HealthAckResponse { Accepted = true };
    }

    /// <summary>处理 <c>POST /api/health/job/finish</c>。</summary>
    public async Task<HealthAckResponse> HandleJobFinishAsync(
        JobFinishRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _timeProvider.GetUtcNow();
        var pendingAlerts = new List<PendingAlert>();
        string? dirtyBotId = null;

        lock (_lock)
        {
            if (!TryGetBotByRunIdLocked(request.RunId, out var state))
            {
                return new HealthAckResponse
                {
                    Accepted = false,
                    NeedReRegister = true,
                    Message = "RunId 已失效，请重新注册。",
                };
            }

            var previousStatus = state.Status;
            var hadAlertTransition = false;
            var jobId = HealthProtoLimits.Truncate(request.JobId.Trim(), HealthProtoLimits.MaxKeyLength)!;
            var execId = HealthProtoLimits.Truncate(request.ExecId.Trim(), HealthProtoLimits.MaxKeyLength)!;
            var formatInfo = HealthProtoLimits.Truncate(request.FormatInfo, HealthProtoLimits.MaxFormatInfoLength);
            var errorMessage = HealthProtoLimits.Truncate(request.ErrorMessage, HealthProtoLimits.MaxDetailLength);

            var job = GetOrCreateJobLocked(state, jobId, displayName: null);
            var previousSuccess = job.LastSuccess;
            var previousFormatInfo = job.LastFormatInfo;
            var startedAt = string.Equals(job.CurrentExecId, execId, StringComparison.Ordinal)
                ? job.CurrentStartedAt
                : null;

            if (string.Equals(job.CurrentExecId, execId, StringComparison.Ordinal) || !job.IsExecuting)
            {
                job.IsExecuting = false;
                job.CurrentExecId = null;
                job.CurrentStartedAt = null;
                job.CurrentDeadlineAt = null;

                if (job.StuckAlerted)
                {
                    job.StuckAlerted = false;
                    hadAlertTransition = true;
                    pendingAlerts.Add(CreatePendingAlert(
                        state,
                        MonitorAlertKind.JobStuckRecovered,
                        IncidentSeverity.Info,
                        isRecovery: true,
                        title: $"{state.BotId} 任务 [{job.DisplayName}] 已结束卡死状态",
                        detail: $"**耗时**: `{Math.Max(0, request.DurationMs)} ms`",
                        occurredAt: now));
                }
            }

            if (job.MissedAlerted)
            {
                job.MissedAlerted = false;
                hadAlertTransition = true;
                pendingAlerts.Add(CreatePendingAlert(
                    state,
                    MonitorAlertKind.JobMissedRecovered,
                    IncidentSeverity.Info,
                    isRecovery: true,
                    title: $"{state.BotId} 任务 [{job.DisplayName}] 已恢复执行",
                    detail: $"**ExecId**: `{execId}`",
                    occurredAt: now));
            }

            job.LastFinishedAt = request.FinishedAt;
            job.LastDurationMs = Math.Max(0, request.DurationMs);
            job.LastSuccess = request.Success;
            job.LastImportant = request.Important;
            job.LastFormatInfo = formatInfo;
            job.LastErrorMessage = request.Success ? null : errorMessage;
            job.NextExpectedStartAt = request.NextExpectedStartAt;
            job.GracePeriodSeconds = Math.Max(0, request.GracePeriodSeconds);

            state.JobHistory.Push(new JobHistoryRecord(
                jobId,
                execId,
                job.DisplayName,
                startedAt,
                request.FinishedAt,
                Math.Max(0, request.DurationMs),
                request.Success,
                request.Important,
                formatInfo,
                request.Success ? null : errorMessage));

            if (!request.Success)
            {
                var shouldAlert = !job.FailureAlerted || (request.Important && !job.FailureEscalatedToImportant);
                if (shouldAlert)
                {
                    job.FailureAlerted = true;
                    hadAlertTransition = true;
                    if (request.Important)
                    {
                        job.FailureEscalatedToImportant = true;
                    }

                    pendingAlerts.Add(CreatePendingAlert(
                        state,
                        MonitorAlertKind.JobFailed,
                        request.Important ? IncidentSeverity.Critical : IncidentSeverity.Error,
                        isRecovery: false,
                        title: $"{state.BotId} 任务 [{job.DisplayName}] 执行失败",
                        detail: errorMessage ?? formatInfo ?? "未提供错误详情",
                        occurredAt: now));
                }
            }
            else if (job.FailureAlerted)
            {
                job.FailureAlerted = false;
                job.FailureEscalatedToImportant = false;
                hadAlertTransition = true;
                pendingAlerts.Add(CreatePendingAlert(
                    state,
                    MonitorAlertKind.JobFailedRecovered,
                    IncidentSeverity.Info,
                    isRecovery: true,
                    title: $"{state.BotId} 任务 [{job.DisplayName}] 已恢复成功",
                    detail: formatInfo is not null
                        ? $"**摘要**: {formatInfo}\n**耗时**: `{Math.Max(0, request.DurationMs)} ms`"
                        : $"**耗时**: `{Math.Max(0, request.DurationMs)} ms`",
                    occurredAt: now));
            }

            if (state.Status != BotHealthStatus.DuplicateConflict)
            {
                RecomputeActiveStatusLocked(state);
            }

            PersistSnapshotLocked();
            if (!request.Success
                || hadAlertTransition
                || state.Status != previousStatus
                || previousSuccess != true
                || !string.Equals(previousFormatInfo, formatInfo, StringComparison.Ordinal))
            {
                dirtyBotId = state.BotId;
            }
        }

        if (dirtyBotId is not null)
        {
            _dashboardNotifier.MarkBotDirty(dirtyBotId);
        }

        await DispatchAlertsAsync(pendingAlerts, cancellationToken);
        return new HealthAckResponse { Accepted = true };
    }

    /// <summary>处理 <c>POST /api/health/incident</c>。</summary>
    public async Task<HealthAckResponse> HandleIncidentAsync(
        IncidentReportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _timeProvider.GetUtcNow();
        var pendingAlerts = new List<PendingAlert>();
        string? dirtyBotId = null;

        lock (_lock)
        {
            if (!TryGetBotByRunIdLocked(request.RunId, out var state))
            {
                return new HealthAckResponse
                {
                    Accepted = false,
                    NeedReRegister = true,
                    Message = "RunId 已失效，请重新注册。",
                };
            }

            var category = HealthProtoLimits.Truncate(request.Category.Trim(), HealthProtoLimits.MaxKeyLength)!;
            var title = HealthProtoLimits.Truncate(request.Title.Trim(), HealthProtoLimits.MaxTitleLength)!;
            var detail = HealthProtoLimits.Truncate(request.Detail, HealthProtoLimits.MaxDetailLength);
            var dedupeKey = HealthProtoLimits.Truncate(
                string.IsNullOrWhiteSpace(request.DedupeKey) ? null : request.DedupeKey.Trim(),
                HealthProtoLimits.MaxKeyLength);

            state.IncidentHistory.Push(new IncidentHistoryRecord(
                category,
                request.Severity,
                title,
                detail,
                dedupeKey,
                request.Resolved,
                request.OccurredAt));

            if (dedupeKey is null)
            {
                pendingAlerts.Add(CreatePendingAlert(
                    state,
                    request.Resolved ? MonitorAlertKind.IncidentResolved : MonitorAlertKind.IncidentTriggered,
                    request.Resolved ? IncidentSeverity.Info : request.Severity,
                    isRecovery: request.Resolved,
                    title: $"{state.BotId} [{category}] {title}",
                    detail: detail,
                    occurredAt: request.OccurredAt));
            }
            else
            {
                var compositeKey = $"{category}:{dedupeKey}";
                if (request.Resolved)
                {
                    if (state.ActiveIncidents.Remove(compositeKey, out var resolvedActive))
                    {
                        pendingAlerts.Add(CreatePendingAlert(
                            state,
                            MonitorAlertKind.IncidentResolved,
                            IncidentSeverity.Info,
                            isRecovery: true,
                            title: $"{state.BotId} [{category}] {title}",
                            detail: detail,
                            occurredAt: request.OccurredAt,
                            downtimeDuration: now - resolvedActive.FirstOccurredAt,
                            suppressedCount: resolvedActive.SuppressedCount));
                    }
                }
                else if (!state.ActiveIncidents.TryGetValue(compositeKey, out var active))
                {
                    state.ActiveIncidents[compositeKey] = new ActiveIncidentState
                    {
                        CompositeKey = compositeKey,
                        DedupeKey = dedupeKey,
                        Category = category,
                        Severity = request.Severity,
                        Title = title,
                        Detail = detail,
                        FirstOccurredAt = request.OccurredAt,
                        LastOccurredAt = request.OccurredAt,
                        OccurrenceCount = 1,
                        SuppressedCount = 0,
                        LastAlertedAt = now,
                        LastAlertedSeverity = request.Severity,
                    };

                    pendingAlerts.Add(CreatePendingAlert(
                        state,
                        MonitorAlertKind.IncidentTriggered,
                        request.Severity,
                        isRecovery: false,
                        title: $"{state.BotId} [{category}] {title}",
                        detail: detail,
                        occurredAt: request.OccurredAt));
                }
                else
                {
                    active.OccurrenceCount++;
                    active.LastOccurredAt = request.OccurredAt;
                    active.Title = title;
                    active.Detail = detail;

                    // 数值越小越严重：Critical(0) < Error(1) < Warning(2) < Info(3)
                    var escalated = (int)request.Severity < (int)active.LastAlertedSeverity;
                    var cooldownElapsed = now - active.LastAlertedAt >= TimeSpan.FromMinutes(_options.IncidentDedupeMinutes);

                    if (escalated || cooldownElapsed)
                    {
                        var suppressed = active.SuppressedCount;
                        active.SuppressedCount = 0;
                        active.Severity = request.Severity;
                        active.LastAlertedSeverity = request.Severity;
                        active.LastAlertedAt = now;

                        pendingAlerts.Add(CreatePendingAlert(
                            state,
                            MonitorAlertKind.IncidentTriggered,
                            request.Severity,
                            isRecovery: false,
                            title: $"{state.BotId} [{category}] {title}",
                            detail: detail,
                            occurredAt: request.OccurredAt,
                            suppressedCount: suppressed));
                    }
                    else
                    {
                        active.SuppressedCount++;
                        if ((int)request.Severity < (int)active.Severity)
                        {
                            active.Severity = request.Severity;
                        }
                    }
                }
            }

            if (state.Status != BotHealthStatus.DuplicateConflict)
            {
                RecomputeActiveStatusLocked(state);
            }

            dirtyBotId = state.BotId;
        }

        _dashboardNotifier.MarkBotDirty(dirtyBotId);
        await DispatchAlertsAsync(pendingAlerts, cancellationToken);
        return new HealthAckResponse { Accepted = true };
    }

    /// <summary>处理 <c>POST /api/health/panel</c>（保存最新附属监控面板快照并触发面板脏刷新）。</summary>
    public Task<HealthAckResponse> HandlePanelAsync(
        PanelReportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _timeProvider.GetUtcNow();
        var panelId = HealthProtoLimits.Truncate(request.PanelId.Trim(), HealthProtoLimits.MaxKeyLength)!;
        var title = HealthProtoLimits.Truncate(request.Title.Trim(), HealthProtoLimits.MaxTitleLength)!;
        var description = HealthProtoLimits.Truncate(request.Description, HealthProtoLimits.MaxPanelDescriptionLength);

        var fields = new List<PanelFieldSpec>();
        if (request.Fields is { Count: > 0 })
        {
            foreach (var field in request.Fields)
            {
                if (fields.Count >= HealthProtoLimits.MaxPanelFields)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(field.Name) || string.IsNullOrWhiteSpace(field.Value))
                {
                    continue;
                }

                fields.Add(new PanelFieldSpec
                {
                    Name = HealthProtoLimits.Truncate(field.Name.Trim(), HealthProtoLimits.MaxPanelFieldNameLength)!,
                    Value = HealthProtoLimits.Truncate(field.Value, HealthProtoLimits.MaxPanelFieldValueLength)!,
                    Inline = field.Inline,
                });
            }
        }

        lock (_lock)
        {
            if (!TryGetBotByRunIdLocked(request.RunId, out var state))
            {
                return Task.FromResult(new HealthAckResponse
                {
                    Accepted = false,
                    NeedReRegister = true,
                    Message = "RunId 已失效，请重新注册。",
                });
            }

            if (!state.Panels.ContainsKey(panelId) && state.Panels.Count >= HealthProtoLimits.MaxPanelsPerBot)
            {
                return Task.FromResult(new HealthAckResponse
                {
                    Accepted = false,
                    Message = $"单个 Bot 的附属面板数量已达上限 {HealthProtoLimits.MaxPanelsPerBot}。",
                });
            }

            var panelKey = PanelMessageBinding.BuildPanelKey(state.BotId, panelId);
            state.Panels[panelId] = new PanelSnapshot(
                panelKey,
                state.BotId,
                panelId,
                title,
                request.StatusLevel,
                description,
                fields,
                request.UpdatedAt == default ? now : request.UpdatedAt,
                now);
        }

        _dashboardNotifier.MarkPanelsDirty();
        return Task.FromResult(new HealthAckResponse { Accepted = true });
    }

    /// <summary>处理 <c>POST /api/health/shutdown</c>。</summary>
    public Task<HealthAckResponse> HandleShutdownAsync(
        BotShutdownRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _timeProvider.GetUtcNow();
        string? dirtyBotId = null;

        lock (_lock)
        {
            if (!TryGetBotByRunIdLocked(request.RunId, out var state))
            {
                return Task.FromResult(new HealthAckResponse
                {
                    Accepted = false,
                    NeedReRegister = false,
                    Message = "未找到对应的活跃 RunId。",
                });
            }

            _runIdToBotId.Remove(request.RunId);
            state.ActiveRunId = null;
            state.ExplicitShutdown = true;
            state.Status = BotHealthStatus.Restarting;
            state.RestartGraceUntil = now.AddSeconds(_options.ShutdownGraceSeconds);
            state.StartupGraceUntil = null;
            state.OfflineAlerted = false;
            state.OfflineSince = null;
            state.Generation++;

            PersistSnapshotLocked();
            dirtyBotId = state.BotId;

            _logger.Info(
                "收到优雅停机报备，进入重启宽限期 {GraceSeconds}s: BotId={BotId}, Reason={Reason}",
                _options.ShutdownGraceSeconds,
                state.BotId,
                request.Reason ?? "(none)");
        }

        _dashboardNotifier.MarkBotDirty(dirtyBotId);
        _dashboardNotifier.MarkSystemDirty();
        return Task.FromResult(new HealthAckResponse { Accepted = true });
    }

    /// <summary>巡检第一阶段：采集 Job 卡死/漏调度告警以及待探查的离线候选。</summary>
    internal EvaluationScanResult CollectEvaluationCandidates(DateTimeOffset now)
    {
        var jobAlerts = new List<PendingAlert>();
        var offlineCandidates = new List<OfflineEvaluationCandidate>();
        var dirtyBotIds = new HashSet<string>(StringComparer.Ordinal);
        var systemDirty = false;
        var heartbeatTimeout = TimeSpan.FromSeconds(_options.HeartbeatTimeoutSeconds);

        lock (_lock)
        {
            foreach (var state in _bots.Values)
            {
                if (state.Status is BotHealthStatus.Stopped or BotHealthStatus.DuplicateConflict)
                {
                    continue;
                }

                if (state.Status == BotHealthStatus.Restarting)
                {
                    if (state.RestartGraceUntil is { } restartUntil && now > restartUntil)
                    {
                        offlineCandidates.Add(new OfflineEvaluationCandidate(
                            state.BotId,
                            state.BinName,
                            state.SystemdUnit,
                            state.LastPid,
                            state.Generation,
                            state.LastHeartbeatAt,
                            $"优雅停机宽限期（{_options.ShutdownGraceSeconds}s）已超时，进程仍未恢复注册"));
                    }

                    continue;
                }

                if (state.Status == BotHealthStatus.Offline)
                {
                    continue;
                }

                // StartupGraceUntil 仅在 Monitor 启动后对已在册但尚未重连的 Bot 生效
                if (state.StartupGraceUntil is { } startupUntil)
                {
                    if (now > startupUntil)
                    {
                        offlineCandidates.Add(new OfflineEvaluationCandidate(
                            state.BotId,
                            state.BinName,
                            state.SystemdUnit,
                            state.LastPid,
                            state.Generation,
                            state.LastHeartbeatAt,
                            "Monitor 重启后的恢复宽限期已过，仍未收到重新注册或心跳"));
                    }

                    continue;
                }

                if (state.LastHeartbeatAt is { } lastHb && now - lastHb > heartbeatTimeout)
                {
                    offlineCandidates.Add(new OfflineEvaluationCandidate(
                        state.BotId,
                        state.BinName,
                        state.SystemdUnit,
                        state.LastPid,
                        state.Generation,
                        state.LastHeartbeatAt,
                        $"超过 {_options.HeartbeatTimeoutSeconds}s 未收到心跳"));
                    continue;
                }

                var previousStatus = state.Status;
                foreach (var job in state.Jobs.Values)
                {
                    var grace = TimeSpan.FromSeconds(Math.Max(0, job.GracePeriodSeconds));

                    if (job.IsExecuting && job.CurrentDeadlineAt is { } deadline && now > deadline + grace && !job.StuckAlerted)
                    {
                        job.StuckAlerted = true;
                        dirtyBotIds.Add(state.BotId);
                        jobAlerts.Add(CreatePendingAlert(
                            state,
                            MonitorAlertKind.JobStuck,
                            IncidentSeverity.Error,
                            isRecovery: false,
                            title: $"{state.BotId} 任务 [{job.DisplayName}] 执行超时疑似卡死",
                            detail: $"**ExecId**: `{job.CurrentExecId}`\n**截止时间**: {OpsAlertCardBuilder.FormatDiscordTimestamp(deadline)}\n**宽限**: `{job.GracePeriodSeconds}s`",
                            occurredAt: now));
                    }

                    if (!job.IsExecuting && job.NextExpectedStartAt is { } nextExpected && now > nextExpected + grace && !job.MissedAlerted)
                    {
                        job.MissedAlerted = true;
                        dirtyBotIds.Add(state.BotId);
                        jobAlerts.Add(CreatePendingAlert(
                            state,
                            MonitorAlertKind.JobMissed,
                            IncidentSeverity.Warning,
                            isRecovery: false,
                            title: $"{state.BotId} 任务 [{job.DisplayName}] 疑似漏调度",
                            detail: $"**预期启动**: {OpsAlertCardBuilder.FormatDiscordTimestamp(nextExpected)}\n**宽限**: `{job.GracePeriodSeconds}s`",
                            occurredAt: now));
                    }
                }

                RecomputeActiveStatusLocked(state);
                if (state.Status != previousStatus)
                {
                    dirtyBotIds.Add(state.BotId);
                    systemDirty = true;
                    PersistSnapshotLocked();
                }
            }
        }

        return new EvaluationScanResult(jobAlerts, offlineCandidates, dirtyBotIds, systemDirty);
    }

    /// <summary>巡检第三阶段：带代际校验提交离线/停服状态迁移，防止探查期间收到心跳造成误判。</summary>
    internal PendingAlert? CommitOfflineTransition(
        OfflineEvaluationCandidate candidate,
        OfflineDiagnosticResult? diagnostic,
        DateTimeOffset now)
    {
        PendingAlert? alert = null;

        lock (_lock)
        {
            if (!_bots.TryGetValue(candidate.BotId, out var state))
            {
                return null;
            }

            if (state.Generation != candidate.Generation
                || state.Status is BotHealthStatus.Offline or BotHealthStatus.Stopped or BotHealthStatus.DuplicateConflict)
            {
                return null;
            }

            state.StartupGraceUntil = null;
            state.RestartGraceUntil = null;
            state.OfflineSince = now;
            state.OfflineAlerted = true;
            state.Generation++;

            if (state.ActiveRunId is { } oldRunId)
            {
                _runIdToBotId.Remove(oldRunId);
                state.ActiveRunId = null;
            }

            var detail = diagnostic is null
                ? $"**原因**: {candidate.Reason}"
                : $"**原因**: {candidate.Reason}\n**诊断**: {diagnostic.Summary}";

            if (diagnostic?.IsGracefulOperatorStop == true)
            {
                state.Status = BotHealthStatus.Stopped;
                alert = CreatePendingAlert(
                    state,
                    MonitorAlertKind.BotStoppedByOperator,
                    IncidentSeverity.Info,
                    isRecovery: false,
                    title: $"{state.BotId} 已正常停服",
                    detail: detail,
                    occurredAt: now);
            }
            else
            {
                state.Status = BotHealthStatus.Offline;
                alert = CreatePendingAlert(
                    state,
                    MonitorAlertKind.BotOffline,
                    diagnostic?.RecommendedSeverity ?? IncidentSeverity.Critical,
                    isRecovery: false,
                    title: $"{state.BotId} 心跳失联离线",
                    detail: detail,
                    occurredAt: now);
            }

            PersistSnapshotLocked();
        }

        return alert;
    }

    /// <summary>向告警端口投递告警（静音期内自动抑制）。</summary>
    internal async Task DispatchAlertsAsync(IEnumerable<PendingAlert> alerts, CancellationToken cancellationToken)
    {
        foreach (var pending in alerts)
        {
            if (pending.IsMuted)
            {
                _logger.Info(
                    "告警处于静音窗口，已抑制发送: BotId={BotId}, Kind={Kind}, Title={Title}",
                    pending.Alert.BotId,
                    pending.Alert.Kind,
                    pending.Alert.Title);
                continue;
            }

            try
            {
                await _alertSink.PublishAsync(pending.Alert, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.Error(
                    ex,
                    "推送健康告警失败: BotId={BotId}, Kind={Kind}",
                    pending.Alert.BotId,
                    pending.Alert.Kind);
            }
        }
    }

    public async Task<bool> SetMuteAsync(string botId, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        var key = botId.Trim();

        lock (_lock)
        {
            if (!_bots.TryGetValue(key, out var state))
            {
                return false;
            }

            state.MutedUntil = duration <= TimeSpan.Zero ? null : now + duration;
            PersistSnapshotLocked();
        }

        await FlushSafeAsync();
        _dashboardNotifier.MarkBotDirty(key);
        return true;
    }

    public async Task<bool> RemoveBotAsync(string botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return false;
        }

        var key = botId.Trim();

        lock (_lock)
        {
            if (!_bots.Remove(key, out var state))
            {
                return false;
            }

            if (state.ActiveRunId is { } runId)
            {
                _runIdToBotId.Remove(runId);
            }

            PersistSnapshotLocked();
        }

        await FlushSafeAsync();
        _dashboardNotifier.MarkSystemDirty();
        return true;
    }

    public async Task SetSystemMessageIdAsync(ulong guildId, ulong channelId, ulong messageId)
    {
        lock (_lock)
        {
            var sameChannel = _guildDashboards.TryGetValue(guildId, out var existing) && existing.ChannelId == channelId;
            var existingBotIds = sameChannel ? [.. existing!.BotListMessageIds] : new List<ulong>();
            var existingPanels = sameChannel ? ClonePanelBindings(existing!.PanelMessages) : [];

            _guildDashboards[guildId] = new GuildDashboardBinding
            {
                GuildId = guildId,
                ChannelId = channelId,
                SystemMessageId = messageId,
                PanelMessages = existingPanels,
                BotListMessageIds = existingBotIds,
            };
            PersistSnapshotLocked();
        }

        await FlushSafeAsync();
    }

    public async Task SetPanelMessagesAsync(ulong guildId, ulong channelId, IReadOnlyList<PanelMessageBinding> panelMessages)
    {
        ArgumentNullException.ThrowIfNull(panelMessages);

        var sanitized = new List<PanelMessageBinding>(panelMessages.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in panelMessages)
        {
            if (string.IsNullOrWhiteSpace(item.PanelKey) || item.MessageId == 0)
            {
                continue;
            }

            var key = item.PanelKey.Trim();
            if (seen.Add(key))
            {
                sanitized.Add(new PanelMessageBinding { PanelKey = key, MessageId = item.MessageId });
            }
        }

        lock (_lock)
        {
            var sameChannel = _guildDashboards.TryGetValue(guildId, out var existing) && existing.ChannelId == channelId;
            var existingSystemId = sameChannel ? existing!.SystemMessageId : 0UL;
            var existingBotIds = sameChannel ? [.. existing!.BotListMessageIds] : new List<ulong>();

            _guildDashboards[guildId] = new GuildDashboardBinding
            {
                GuildId = guildId,
                ChannelId = channelId,
                SystemMessageId = existingSystemId,
                PanelMessages = sanitized,
                BotListMessageIds = existingBotIds,
            };
            PersistSnapshotLocked();
        }

        await FlushSafeAsync();
    }

    public async Task SetBotListMessageIdsAsync(ulong guildId, ulong channelId, IReadOnlyList<ulong> messageIds)
    {
        ArgumentNullException.ThrowIfNull(messageIds);

        var sanitized = new List<ulong>(messageIds.Count);
        var seen = new HashSet<ulong>();
        foreach (var id in messageIds)
        {
            if (id != 0 && seen.Add(id))
            {
                sanitized.Add(id);
            }
        }

        lock (_lock)
        {
            var sameChannel = _guildDashboards.TryGetValue(guildId, out var existing) && existing.ChannelId == channelId;
            var existingSystemId = sameChannel ? existing!.SystemMessageId : 0UL;
            var existingPanels = sameChannel ? ClonePanelBindings(existing!.PanelMessages) : [];

            _guildDashboards[guildId] = new GuildDashboardBinding
            {
                GuildId = guildId,
                ChannelId = channelId,
                SystemMessageId = existingSystemId,
                PanelMessages = existingPanels,
                BotListMessageIds = sanitized,
            };
            PersistSnapshotLocked();
        }

        await FlushSafeAsync();
    }

    public IReadOnlyList<PanelSnapshot> GetAllPanelSnapshots()
    {
        lock (_lock)
        {
            return _bots.Values
                .SelectMany(b => b.Panels.Values)
                .OrderBy(p => p.PanelKey, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public async Task ClearLegacyBotCardBindingsAsync()
    {
        var cleared = false;

        lock (_lock)
        {
            foreach (var state in _bots.Values)
            {
                if (state.CardMessages.Count > 0)
                {
                    state.CardMessages.Clear();
                    cleared = true;
                }
            }

            if (cleared)
            {
                PersistSnapshotLocked();
            }
        }

        if (cleared)
        {
            await FlushSafeAsync();
        }
    }

    public IReadOnlyList<BotRuntimeSnapshot> GetAllSnapshots()
    {
        lock (_lock)
        {
            return _bots.Values
                .OrderBy(b => b.BotId, StringComparer.OrdinalIgnoreCase)
                .Select(BuildSnapshotLocked)
                .ToList();
        }
    }

    public bool TryGetSnapshot(string botId, out BotRuntimeSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            snapshot = null!;
            return false;
        }

        lock (_lock)
        {
            if (_bots.TryGetValue(botId.Trim(), out var state))
            {
                snapshot = BuildSnapshotLocked(state);
                return true;
            }
        }

        snapshot = null!;
        return false;
    }

    public IReadOnlyList<GuildDashboardBinding> GetGuildDashboardBindings()
    {
        lock (_lock)
        {
            return _guildDashboards.Values
                .Select(b => new GuildDashboardBinding
                {
                    GuildId = b.GuildId,
                    ChannelId = b.ChannelId,
                    SystemMessageId = b.SystemMessageId,
                    PanelMessages = ClonePanelBindings(b.PanelMessages),
                    BotListMessageIds = [.. b.BotListMessageIds],
                })
                .ToList();
        }
    }

    public async Task FlushAsync()
    {
        await _store.FlushAsync();
    }

    private void LoadFromStore()
    {
        var doc = _store.Read();
        var now = _timeProvider.GetUtcNow();
        var startupGrace = TimeSpan.FromSeconds(Math.Max(_options.HeartbeatTimeoutSeconds, MinStartupGraceSeconds));

        lock (_lock)
        {
            _guildDashboards.Clear();
            foreach (var binding in doc.GuildDashboards)
            {
                if (binding.GuildId != 0)
                {
                    binding.PanelMessages ??= [];
                    binding.BotListMessageIds ??= [];
                    _guildDashboards[binding.GuildId] = binding;
                }
            }

            _bots.Clear();
            _runIdToBotId.Clear();
            foreach (var entry in doc.Bots)
            {
                if (string.IsNullOrWhiteSpace(entry.BotId))
                {
                    continue;
                }

                var state = new BotState(
                    entry.BotId,
                    _options.JobHistoryCapacity,
                    _options.IncidentHistoryCapacity)
                {
                    BinName = entry.BinName,
                    Version = entry.Version,
                    StartupId = entry.StartupId,
                    LastPid = entry.LastPid,
                    SystemdUnit = entry.SystemdUnit,
                    StartedAt = entry.StartedAt,
                    LastHeartbeatAt = entry.LastHeartbeatAt,
                    MutedUntil = entry.MutedUntil,
                    CardMessages = [.. entry.CardMessages],
                };

                ApplyInitialJobs(state, entry.KnownJobs, resetRuntimeState: false);

                if (entry.LastKnownStatus == BotHealthStatus.Stopped)
                {
                    state.Status = BotHealthStatus.Stopped;
                    state.OfflineAlerted = true;
                    state.ExplicitShutdown = true;
                }
                else if (entry.LastKnownStatus == BotHealthStatus.Offline)
                {
                    state.Status = BotHealthStatus.Offline;
                    state.OfflineAlerted = true;
                    state.OfflineSince = entry.LastHeartbeatAt ?? now;
                }
                else
                {
                    state.Status = entry.LastKnownStatus == BotHealthStatus.Restarting
                        ? BotHealthStatus.Restarting
                        : BotHealthStatus.Online;
                    if (state.Status == BotHealthStatus.Restarting)
                    {
                        state.RestartGraceUntil = now.AddSeconds(_options.ShutdownGraceSeconds);
                        state.ExplicitShutdown = true;
                    }
                    else
                    {
                        state.StartupGraceUntil = now + startupGrace;
                    }
                }

                _bots[state.BotId] = state;
            }
        }

        _logger.Info("已从持久化注册表恢复 {BotCount} 个 Bot 与 {GuildCount} 个展示板绑定", _bots.Count, _guildDashboards.Count);
    }

    private void PersistSnapshotLocked()
    {
        var doc = new MonitorRegistryDocument
        {
            SchemaVersion = 1,
            GuildDashboards = _guildDashboards.Values
                .OrderBy(g => g.GuildId)
                .Select(g => new GuildDashboardBinding
                {
                    GuildId = g.GuildId,
                    ChannelId = g.ChannelId,
                    SystemMessageId = g.SystemMessageId,
                    PanelMessages = ClonePanelBindings(g.PanelMessages),
                    BotListMessageIds = [.. g.BotListMessageIds],
                })
                .ToList(),
            Bots = _bots.Values
                .OrderBy(b => b.BotId, StringComparer.OrdinalIgnoreCase)
                .Select(b => new BotRegistryEntry
                {
                    BotId = b.BotId,
                    BinName = b.BinName,
                    Version = b.Version,
                    StartupId = b.StartupId,
                    LastPid = b.LastPid,
                    SystemdUnit = b.SystemdUnit,
                    StartedAt = b.StartedAt,
                    LastHeartbeatAt = b.LastHeartbeatAt,
                    LastKnownStatus = b.Status,
                    MutedUntil = b.MutedUntil,
                    CardMessages = b.CardMessages
                        .Select(c => new BotCardBinding
                        {
                            GuildId = c.GuildId,
                            ChannelId = c.ChannelId,
                            MessageId = c.MessageId,
                        })
                        .ToList(),
                    KnownJobs = b.Jobs.Values
                        .OrderBy(j => j.JobId, StringComparer.OrdinalIgnoreCase)
                        .Select(j => new JobRegistrationSpec
                        {
                            JobId = j.JobId,
                            DisplayName = j.DisplayName,
                            NextExpectedStartAt = j.NextExpectedStartAt,
                            GracePeriodSeconds = j.GracePeriodSeconds,
                        })
                        .ToList(),
                })
                .ToList(),
        };

        _store.Set(doc);
    }

    private static List<PanelMessageBinding> ClonePanelBindings(List<PanelMessageBinding> source) =>
        source
            .Where(p => !string.IsNullOrWhiteSpace(p.PanelKey) && p.MessageId != 0)
            .Select(p => new PanelMessageBinding { PanelKey = p.PanelKey, MessageId = p.MessageId })
            .ToList();

    private async Task FlushSafeAsync()
    {
        try
        {
            await _store.FlushAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "刷新注册表持久化失败");
        }
    }

    private bool TryGetBotByRunIdLocked(string runId, out BotState state)
    {
        if (!string.IsNullOrWhiteSpace(runId)
            && _runIdToBotId.TryGetValue(runId, out var botId)
            && _bots.TryGetValue(botId, out state!))
        {
            return true;
        }

        state = null!;
        return false;
    }

    private void ReplaceActiveRunIdLocked(BotState state, out string newRunId)
    {
        if (state.ActiveRunId is { } oldRunId)
        {
            _runIdToBotId.Remove(oldRunId);
        }

        newRunId = AllocateRunId();
        state.ActiveRunId = newRunId;
        _runIdToBotId[newRunId] = state.BotId;
    }

    private static string AllocateRunId() => NanoId.Generate();

    private static List<JobRegistrationSpec> SanitizeInitialJobs(List<JobRegistrationSpec>? jobs)
    {
        if (jobs is null || jobs.Count == 0)
        {
            return [];
        }

        var result = new List<JobRegistrationSpec>();
        foreach (var job in jobs)
        {
            if (result.Count >= HealthProtoLimits.MaxInitialJobs)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(job.JobId))
            {
                continue;
            }

            result.Add(new JobRegistrationSpec
            {
                JobId = HealthProtoLimits.Truncate(job.JobId.Trim(), HealthProtoLimits.MaxKeyLength)!,
                DisplayName = HealthProtoLimits.Truncate(
                    string.IsNullOrWhiteSpace(job.DisplayName) ? null : job.DisplayName.Trim(),
                    HealthProtoLimits.MaxKeyLength),
                NextExpectedStartAt = job.NextExpectedStartAt,
                GracePeriodSeconds = Math.Max(0, job.GracePeriodSeconds),
            });
        }

        return result;
    }

    private static void ApplyInitialJobs(BotState state, IReadOnlyList<JobRegistrationSpec> specs, bool resetRuntimeState)
    {
        if (resetRuntimeState)
        {
            foreach (var job in state.Jobs.Values)
            {
                job.IsExecuting = false;
                job.CurrentExecId = null;
                job.CurrentStartedAt = null;
                job.CurrentDeadlineAt = null;
                job.NextExpectedStartAt = null;
                job.StuckAlerted = false;
                job.MissedAlerted = false;
                job.FailureAlerted = false;
                job.FailureEscalatedToImportant = false;
            }
        }

        foreach (var spec in specs)
        {
            var job = GetOrCreateJobLocked(state, spec.JobId, spec.DisplayName);
            job.GracePeriodSeconds = Math.Max(0, spec.GracePeriodSeconds);
            if (spec.NextExpectedStartAt is { } incomingNext)
            {
                if (resetRuntimeState
                    || job.NextExpectedStartAt is not { } existingNext
                    || incomingNext > existingNext)
                {
                    job.NextExpectedStartAt = incomingNext;
                }
            }
        }
    }

    private static JobState GetOrCreateJobLocked(BotState state, string jobId, string? displayName)
    {
        if (!state.Jobs.TryGetValue(jobId, out var job))
        {
            job = new JobState(jobId, displayName ?? jobId);
            state.Jobs[jobId] = job;
        }
        else if (!string.IsNullOrWhiteSpace(displayName))
        {
            job.DisplayName = displayName;
        }

        return job;
    }

    private static void RecomputeActiveStatusLocked(BotState state)
    {
        if (state.Status == BotHealthStatus.DuplicateConflict)
        {
            return;
        }

        var hasJobIssue = state.Jobs.Values.Any(j => j.StuckAlerted || j.MissedAlerted || j.FailureAlerted);
        var hasIncidentIssue = state.ActiveIncidents.Values.Any(i => i.Severity != IncidentSeverity.Info);

        state.Status = (hasJobIssue || hasIncidentIssue)
            ? BotHealthStatus.Degraded
            : BotHealthStatus.Online;
    }

    private PendingAlert CreatePendingAlert(
        BotState state,
        MonitorAlertKind kind,
        IncidentSeverity severity,
        bool isRecovery,
        string title,
        string? detail,
        DateTimeOffset occurredAt,
        TimeSpan? downtimeDuration = null,
        int suppressedCount = 0)
    {
        var now = _timeProvider.GetUtcNow();
        var isMuted = state.MutedUntil is { } until && until > now;

        var alert = new MonitorAlertEvent(
            kind,
            state.BotId,
            state.BinName,
            state.SystemdUnit,
            state.LastPid,
            severity,
            isRecovery,
            title,
            detail,
            occurredAt,
            downtimeDuration,
            suppressedCount);

        return new PendingAlert(alert, isMuted);
    }

    private static BotRuntimeSnapshot BuildSnapshotLocked(BotState state)
    {
        var jobs = state.Jobs.Values
            .OrderBy(j => j.JobId, StringComparer.OrdinalIgnoreCase)
            .Select(j => new JobStateSnapshot(
                j.JobId,
                j.DisplayName,
                j.IsExecuting,
                j.CurrentExecId,
                j.CurrentStartedAt,
                j.CurrentDeadlineAt,
                j.LastFinishedAt,
                j.LastDurationMs,
                j.LastSuccess,
                j.LastImportant,
                j.LastFormatInfo,
                j.LastErrorMessage,
                j.NextExpectedStartAt,
                j.StuckAlerted,
                j.MissedAlerted))
            .ToList();

        var activeIncidents = state.ActiveIncidents.Values
            .OrderBy(i => (int)i.Severity)
            .ThenByDescending(i => i.LastOccurredAt)
            .Select(i => new ActiveIncidentSnapshot(
                i.DedupeKey,
                i.Category,
                i.Severity,
                i.Title,
                i.Detail,
                i.FirstOccurredAt,
                i.LastOccurredAt,
                i.OccurrenceCount,
                i.SuppressedCount))
            .ToList();

        return new BotRuntimeSnapshot(
            state.BotId,
            state.BinName,
            state.Version,
            state.StartupId,
            state.LastPid,
            state.SystemdUnit,
            state.StartedAt,
            state.LastHeartbeatAt,
            state.Status,
            state.RestartCount,
            state.MutedUntil,
            state.DuplicateConflictWarning,
            state.LatestHeartbeat,
            jobs,
            state.JobHistory.PeekNewest(state.JobHistory.Count),
            activeIncidents,
            state.IncidentHistory.PeekNewest(state.IncidentHistory.Count),
            state.CardMessages
                .Select(c => new BotCardBinding
                {
                    GuildId = c.GuildId,
                    ChannelId = c.ChannelId,
                    MessageId = c.MessageId,
                })
                .ToList());
    }

    private sealed class BotState(string botId, int jobHistoryCapacity, int incidentHistoryCapacity)
    {
        public string BotId { get; } = botId;
        public string BinName { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string StartupId { get; set; } = string.Empty;
        public int LastPid { get; set; }
        public string? SystemdUnit { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? LastHeartbeatAt { get; set; }
        public string? ActiveRunId { get; set; }
        public BotHealthStatus Status { get; set; } = BotHealthStatus.Online;
        public int RestartCount { get; set; }
        public DateTimeOffset? MutedUntil { get; set; }
        public bool ExplicitShutdown { get; set; }
        public DateTimeOffset? StartupGraceUntil { get; set; }
        public DateTimeOffset? RestartGraceUntil { get; set; }
        public DateTimeOffset? OfflineSince { get; set; }
        public bool OfflineAlerted { get; set; }
        public bool ConflictAlerted { get; set; }
        public DateTimeOffset? LastConflictAlertAt { get; set; }
        public string? DuplicateConflictWarning { get; set; }
        public long Generation { get; set; }
        public HeartbeatSnapshot? LatestHeartbeat { get; set; }
        public List<BotCardBinding> CardMessages { get; set; } = [];
        public Dictionary<string, PanelSnapshot> Panels { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, JobState> Jobs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ActiveIncidentState> ActiveIncidents { get; } = new(StringComparer.Ordinal);
        public RingBuffer<JobHistoryRecord> JobHistory { get; } = new(Math.Max(1, jobHistoryCapacity));
        public RingBuffer<IncidentHistoryRecord> IncidentHistory { get; } = new(Math.Max(1, incidentHistoryCapacity));
    }

    private sealed class JobState(string jobId, string displayName)
    {
        public string JobId { get; } = jobId;
        public string DisplayName { get; set; } = displayName;
        public bool IsExecuting { get; set; }
        public string? CurrentExecId { get; set; }
        public DateTimeOffset? CurrentStartedAt { get; set; }
        public DateTimeOffset? CurrentDeadlineAt { get; set; }
        public int GracePeriodSeconds { get; set; } = 120;
        public DateTimeOffset? LastFinishedAt { get; set; }
        public long? LastDurationMs { get; set; }
        public bool? LastSuccess { get; set; }
        public bool LastImportant { get; set; }
        public string? LastFormatInfo { get; set; }
        public string? LastErrorMessage { get; set; }
        public DateTimeOffset? NextExpectedStartAt { get; set; }
        public bool StuckAlerted { get; set; }
        public bool MissedAlerted { get; set; }
        public bool FailureAlerted { get; set; }
        public bool FailureEscalatedToImportant { get; set; }
    }

    private sealed class ActiveIncidentState
    {
        public required string CompositeKey { get; init; }
        public required string DedupeKey { get; init; }
        public required string Category { get; init; }
        public IncidentSeverity Severity { get; set; }
        public required string Title { get; set; }
        public string? Detail { get; set; }
        public required DateTimeOffset FirstOccurredAt { get; init; }
        public DateTimeOffset LastOccurredAt { get; set; }
        public int OccurrenceCount { get; set; }
        public int SuppressedCount { get; set; }
        public DateTimeOffset LastAlertedAt { get; set; }
        public IncidentSeverity LastAlertedSeverity { get; set; }
    }
}
