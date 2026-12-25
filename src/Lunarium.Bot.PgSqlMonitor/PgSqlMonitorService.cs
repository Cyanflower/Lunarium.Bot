using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.PgSqlMonitor.Model;
using Lunarium.Bot.PgSqlMonitor.Monitoring;
using Lunarium.Bot.PgSqlMonitor.Probing;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lunarium.Bot.PgSqlMonitor;

/// <summary>
/// 无 Discord 轻探针宿主服务：
/// 周期采集 PostgreSQL 只读指标、慢查询/锁等待、表维护、备份与 SSL 证书，
/// 并通过本机 HTTP 上报给 <c>Lunarium.Bot.HealthMonitor</c>（包含独立 🐘 PostgreSQL Embed 面板）。
/// </summary>
public sealed class PgSqlMonitorService : IHostedService
{
    internal const string CoreSampleJobId = "pg-core-sample";
    internal const string ActivityCheckJobId = "pg-activity-check";
    internal const string MaintenanceCheckJobId = "pg-maintenance-check";

    private readonly ILogger _logger;
    private readonly IServiceProvider _privateServices;
    private readonly ConfigLoader<PgSqlMonitorConfig> _configLoader;
    private readonly HealthMonitor _healthMonitor;
    private readonly IPgSqlProbe _pgProbe;
    private readonly ILocalArtifactProbe _artifactProbe;
    private readonly PgMetricsEngine _metricsEngine;
    private readonly PgHealthEvaluator _evaluator;
    private readonly TimeProvider _timeProvider;

    private CancellationTokenSource? _cts;
    private List<Task> _loops = [];
    private PgActivitySnapshot? _latestActivity;
    private PgMaintenanceSnapshot? _latestMaintenance;
    private BackupStatusSnapshot? _latestBackup;
    private SslCertStatusSnapshot? _latestCert;

    public PgSqlMonitorService(ILogger logger)
    {
        _logger = logger.ForContext(LogConfigurator.RootContext);
        _logger.Info("初始化 PgSqlMonitorService...");

        _privateServices = ConfigurePrivateServices(_logger);
        try
        {
            _configLoader = _privateServices.GetRequiredService<ConfigLoader<PgSqlMonitorConfig>>();
            _healthMonitor = _privateServices.GetRequiredService<HealthMonitor>();
            _pgProbe = _privateServices.GetRequiredService<IPgSqlProbe>();
            _artifactProbe = _privateServices.GetRequiredService<ILocalArtifactProbe>();
            _metricsEngine = _privateServices.GetRequiredService<PgMetricsEngine>();
            _evaluator = _privateServices.GetRequiredService<PgHealthEvaluator>();
            _timeProvider = _privateServices.GetRequiredService<TimeProvider>();
        }
        catch
        {
            (_privateServices as IDisposable)?.Dispose();
            throw;
        }

        _logger.Info("✅ PgSqlMonitorService 初始化完成。");
    }

    internal PgSqlMonitorService(
        ILogger logger,
        ConfigLoader<PgSqlMonitorConfig> configLoader,
        HealthMonitor healthMonitor,
        IPgSqlProbe pgProbe,
        ILocalArtifactProbe artifactProbe,
        PgMetricsEngine metricsEngine,
        PgHealthEvaluator evaluator,
        TimeProvider? timeProvider = null)
    {
        _logger = logger.ForContext(LogConfigurator.RootContext);
        _privateServices = new ServiceCollection().BuildServiceProvider();
        _configLoader = configLoader;
        _healthMonitor = healthMonitor;
        _pgProbe = pgProbe;
        _artifactProbe = artifactProbe;
        _metricsEngine = metricsEngine;
        _evaluator = evaluator;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private static IServiceProvider ConfigurePrivateServices(ILogger logger)
    {
        return new ServiceCollection()
            .AddSingleton(logger)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ConfigLoader<PgSqlMonitorConfig>>()
            .AddSingleton<PgMetricsEngine>()
            .AddSingleton<IPgSqlProbe>(sp => new NpgsqlProbe(
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<ConfigLoader<PgSqlMonitorConfig>>().Value.Database))
            .AddSingleton<ILocalArtifactProbe, LocalArtifactProbe>()
            .AddSingleton<PgHealthEvaluator>(sp =>
            {
                var config = sp.GetRequiredService<ConfigLoader<PgSqlMonitorConfig>>().Value;
                return new PgHealthEvaluator(
                    config.Thresholds,
                    new HealthMonitorIncidentSink(() => sp.GetRequiredService<HealthMonitor>()));
            })
            .AddSingleton<HealthMonitor>(sp =>
            {
                var config = sp.GetRequiredService<ConfigLoader<PgSqlMonitorConfig>>().Value;
                var evaluator = sp.GetRequiredService<PgHealthEvaluator>();
                return new HealthMonitor(
                    sp.GetRequiredService<ILogger>(),
                    config.HealthConfig,
                    evaluator.CaptureHeartbeatState);
            })
            .BuildServiceProvider();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var cfg = _configLoader.Value;
        var now = _timeProvider.GetUtcNow();

        _healthMonitor.RegisterJobs(
        [
            new JobRegistrationSpec
            {
                JobId = CoreSampleJobId,
                DisplayName = "核心性能采样",
                NextExpectedStartAt = now.AddSeconds(cfg.Schedule.CoreMetricsIntervalSeconds),
                GracePeriodSeconds = 120,
            },
            new JobRegistrationSpec
            {
                JobId = ActivityCheckJobId,
                DisplayName = "活动与锁阻塞巡检",
                NextExpectedStartAt = now.AddSeconds(cfg.Schedule.ActivityCheckIntervalSeconds),
                GracePeriodSeconds = 90,
            },
            new JobRegistrationSpec
            {
                JobId = MaintenanceCheckJobId,
                DisplayName = "维护/备份/证书巡检",
                NextExpectedStartAt = now.AddMinutes(cfg.Schedule.MaintenanceCheckIntervalMinutes),
                GracePeriodSeconds = 300,
            },
        ]);
        _healthMonitor.StartReporting();

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loops =
        [
            Task.Run(() => RunPeriodicLoopAsync(
                TimeSpan.FromSeconds(cfg.Schedule.CoreMetricsIntervalSeconds),
                () => RunCoreSampleOnceAsync(token),
                token)),
            Task.Run(() => RunPeriodicLoopAsync(
                TimeSpan.FromSeconds(cfg.Schedule.ActivityCheckIntervalSeconds),
                () => RunActivityCheckOnceAsync(token),
                token)),
            Task.Run(() => RunPeriodicLoopAsync(
                TimeSpan.FromMinutes(cfg.Schedule.MaintenanceCheckIntervalMinutes),
                () => RunMaintenanceCheckOnceAsync(token),
                token)),
        ];

        _logger.Info(
            "PgSqlMonitor 已启动: Target={Host}:{Port}/{Db}, Core={Core}s, Activity={Act}s, Maint={Maint}m",
            cfg.Database.Host,
            cfg.Database.Port,
            cfg.Database.Database,
            cfg.Schedule.CoreMetricsIntervalSeconds,
            cfg.Schedule.ActivityCheckIntervalSeconds,
            cfg.Schedule.MaintenanceCheckIntervalMinutes);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Info("正在停止 PgSqlMonitorService...");

        await _healthMonitor.StopReportingAsync("GracefulShutdown", CancellationToken.None);

        if (_cts is not null)
        {
            await _cts.CancelAsync();
        }

        if (_loops.Count > 0)
        {
            try
            {
                await Task.WhenAll(_loops).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "停止 PgSqlMonitor 采集循环超时或异常");
            }
        }

        _cts?.Dispose();
        _cts = null;

        if (_privateServices is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }

        _logger.Info("✅ PgSqlMonitorService 已停止。");
    }

    internal async Task RunCoreSampleOnceAsync(CancellationToken cancellationToken)
    {
        var cfg = _configLoader.Value;
        var interval = TimeSpan.FromSeconds(cfg.Schedule.CoreMetricsIntervalSeconds);

        await _healthMonitor.RunJobAsync(
            CoreSampleJobId,
            async ctx =>
            {
                ctx.SetNextExpectedStart(_timeProvider.GetUtcNow() + interval);
                try
                {
                    var raw = await _pgProbe.ProbeCoreMetricsAsync(cancellationToken);
                    var sample = _metricsEngine.Ingest(raw);
                    _evaluator.EvaluateCoreMetrics(sample);

                    var tpsPart = sample.Tps is { } tps ? $"{tps:F1} TPS" : "基准首帧";
                    var hitPart = sample.CacheHitPercent is { } ch ? $"命中 {ch:F1}%" : "命中 N/A";
                    ctx.SetSummary($"连接 {raw.TotalConnections}/{raw.MaxConnections} · {tpsPart} · {hitPart} · RTT {raw.RttMs}ms");
                    PublishPanelSnapshot();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var unitStatus = await _artifactProbe.ProbeSystemdUnitAsync(cfg.Database.SystemdUnit, cancellationToken);
                    _evaluator.RecordConnectionFailure(ex, unitStatus);
                    PublishPanelSnapshot();
                    ctx.MarkFailed($"{ex.GetType().Name}: {ex.Message}", important: true);
                    _logger.Error(ex, "核心性能采样失败: Target={Host}:{Port}/{Db}", cfg.Database.Host, cfg.Database.Port, cfg.Database.Database);
                }
            },
            new HealthJobOptions
            {
                DisplayName = "核心性能采样",
                Timeout = TimeSpan.FromSeconds(30),
                GracePeriod = TimeSpan.FromSeconds(120),
                ImportantOnFailure = true,
            },
            cancellationToken);
    }

    internal async Task RunActivityCheckOnceAsync(CancellationToken cancellationToken)
    {
        var cfg = _configLoader.Value;
        var interval = TimeSpan.FromSeconds(cfg.Schedule.ActivityCheckIntervalSeconds);

        await _healthMonitor.RunJobAsync(
            ActivityCheckJobId,
            async ctx =>
            {
                ctx.SetNextExpectedStart(_timeProvider.GetUtcNow() + interval);
                try
                {
                    var snapshot = await _pgProbe.ProbeActivityAndLocksAsync(
                        cfg.Thresholds.LongQueryWarnSeconds,
                        cfg.Thresholds.IdleInTxWarnSeconds,
                        cfg.Thresholds.LockWaitWarnSeconds,
                        cancellationToken);
                    Volatile.Write(ref _latestActivity, snapshot);
                    _evaluator.EvaluateActivity(snapshot);

                    var stmtState = snapshot.StatStatementsAvailable ? "TopSQL 正常" : "TopSQL 未启用";
                    ctx.SetSummary($"慢查询 {snapshot.LongQueries.Count} · 长事务 {snapshot.IdleInTransactions.Count} · 锁等待 {snapshot.LockWaiters.Count} · {stmtState}");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ctx.MarkFailed($"{ex.GetType().Name}: {ex.Message}", important: false);
                    _logger.Warning(ex, "活动与锁阻塞巡检失败");
                }
            },
            new HealthJobOptions
            {
                DisplayName = "活动与锁阻塞巡检",
                Timeout = TimeSpan.FromSeconds(20),
                GracePeriod = TimeSpan.FromSeconds(90),
                ImportantOnFailure = false,
            },
            cancellationToken);
    }

    internal async Task RunMaintenanceCheckOnceAsync(CancellationToken cancellationToken)
    {
        var cfg = _configLoader.Value;
        var interval = TimeSpan.FromMinutes(cfg.Schedule.MaintenanceCheckIntervalMinutes);
        var now = _timeProvider.GetUtcNow();

        await _healthMonitor.RunJobAsync(
            MaintenanceCheckJobId,
            async ctx =>
            {
                ctx.SetNextExpectedStart(now + interval);
                try
                {
                    var backup = _artifactProbe.CheckBackup(cfg.BackupCheck, now);
                    var cert = _artifactProbe.CheckSslCertificate(cfg.SslCertCheck, now);
                    var maint = await _pgProbe.ProbeMaintenanceAsync(cancellationToken);

                    Volatile.Write(ref _latestBackup, backup);
                    Volatile.Write(ref _latestCert, cert);
                    Volatile.Write(ref _latestMaintenance, maint);

                    _evaluator.EvaluateMaintenance(maint, backup, cert, cfg.SslCertCheck);
                    ctx.SetSummary($"XID {PgSparklineFormatter.FormatCompactCount(maint.MaxXidAge)} · {backup.Summary}");
                    if (_metricsEngine.GetSnapshot().Latest is not null || _evaluator.LastConnectionError is not null)
                    {
                        PublishPanelSnapshot();
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ctx.MarkFailed($"{ex.GetType().Name}: {ex.Message}", important: false);
                    _logger.Warning(ex, "维护/备份/证书巡检失败");
                }
            },
            new HealthJobOptions
            {
                DisplayName = "维护/备份/证书巡检",
                Timeout = TimeSpan.FromSeconds(30),
                GracePeriod = TimeSpan.FromSeconds(300),
                ImportantOnFailure = false,
            },
            cancellationToken);
    }

    private void PublishPanelSnapshot()
    {
        var cfg = _configLoader.Value;
        var now = _timeProvider.GetUtcNow();
        var (statusLevel, description, fields) = PgPanelBuilder.Build(
            _metricsEngine.GetSnapshot(),
            Volatile.Read(ref _latestActivity),
            Volatile.Read(ref _latestMaintenance),
            Volatile.Read(ref _latestBackup),
            Volatile.Read(ref _latestCert),
            _evaluator.IsConnected,
            _evaluator.LastConnectionError,
            now);

        _healthMonitor.ReportPanel(cfg.Panel.PanelId, cfg.Panel.Title, statusLevel, description, fields, now);
    }

    private static async Task RunPeriodicLoopAsync(
        TimeSpan interval,
        Func<Task> action,
        CancellationToken cancellationToken)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
        }

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await action();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private sealed class HealthMonitorIncidentSink(Func<HealthMonitor> monitorAccessor) : IPgIncidentSink
    {
        public void Report(string category, IncidentSeverity severity, string title, string? detail, string dedupeKey) =>
            monitorAccessor().ReportIncident(category, severity, title, detail, dedupeKey);

        public void Resolve(string category, string dedupeKey, string title, string? detail = null) =>
            monitorAccessor().ResolveIncident(category, dedupeKey, title, detail);
    }
}
