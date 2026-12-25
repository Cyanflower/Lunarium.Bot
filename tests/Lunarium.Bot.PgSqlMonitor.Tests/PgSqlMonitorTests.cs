using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.PgSqlMonitor.Model;
using Lunarium.Bot.PgSqlMonitor.Monitoring;
using Lunarium.Bot.PgSqlMonitor.Probing;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.PgSqlMonitor.Tests;

public sealed class PgSqlMonitorTests
{
    private const string AuthToken = "pg-test-token";

    [Fact]
    public void ConfigValidation_AcceptsValidDefaultsAndRejectsInvalidRanges()
    {
        var valid = new PgSqlMonitorConfig();
        Assert.Empty(Validate(valid));

        valid.Database.SslMode = "InvalidSsl";
        valid.Thresholds.CacheHitErrorPercent = 99;
        valid.Thresholds.CacheHitWarnPercent = 95;
        valid.BackupCheck.Enabled = true;
        valid.BackupCheck.Directory = "";
        valid.Database.SystemdUnit = "bad;rm -rf /";

        var errors = Validate(valid);
        Assert.Contains(errors, e => e.ErrorMessage!.Contains("SslMode", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.ErrorMessage!.Contains("CacheHitErrorPercent", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.ErrorMessage!.Contains("Directory", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.ErrorMessage!.Contains("systemd unit", StringComparison.Ordinal));
    }

    [Fact]
    public void PgMetricsEngine_ComputesDeltas_AndResetsSafelyOnRestartOrRegression()
    {
        var engine = new PgMetricsEngine();
        var t0 = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var start1 = t0.AddDays(-1);

        var first = engine.Ingest(MakeRaw(t0, start1, xactCommit: 1000, xactRollback: 10, blksRead: 100, blksHit: 900, tempBytes: 0, walBytes: 10 * 1024 * 1024, deadlocks: 1, cpTimed: 10, cpReq: 2));
        Assert.Null(first.Tps);
        Assert.Equal(90.0, first.CacheHitPercent);
        Assert.Equal(0, first.DeadlockDelta);

        var second = engine.Ingest(MakeRaw(t0.AddSeconds(60), start1, xactCommit: 1540, xactRollback: 70, blksRead: 200, blksHit: 1800, tempBytes: 32 * 1024 * 1024, walBytes: 70 * 1024 * 1024, deadlocks: 3, cpTimed: 13, cpReq: 3));
        Assert.Equal(10.0, second.Tps!.Value, precision: 3);
        Assert.Equal(10.0, second.RollbackPercent!.Value, precision: 3);
        Assert.Equal(90.0, second.CacheHitPercent!.Value, precision: 3);
        Assert.Equal(32.0, second.TempMbPerMin!.Value, precision: 3);
        Assert.Equal(60.0, second.WalMbPerMin!.Value, precision: 3);
        Assert.Equal(25.0, second.RequestedCheckpointPercent!.Value, precision: 3);
        Assert.Equal(2, second.DeadlockDelta);

        // PG 重启或统计重置导致计数器变小：不能出现负数 TPS/WAL/DeadlockDelta
        var reset = engine.Ingest(MakeRaw(t0.AddSeconds(120), start1.AddMinutes(1), xactCommit: 10, xactRollback: 0, blksRead: 1, blksHit: 99, tempBytes: 0, walBytes: 1024, deadlocks: 0, cpTimed: 0, cpReq: 0));
        Assert.True(reset.CounterResetDetected);
        Assert.Null(reset.Tps);
        Assert.Null(reset.WalMbPerMin);
        Assert.Equal(0, reset.DeadlockDelta);

        var snapshot = engine.GetSnapshot();
        Assert.Equal(3, snapshot.SampleCount);
        Assert.Equal(5, snapshot.TpsTimeline.Buckets.Length);
    }

    [Fact]
    public void PgPanelBuilder_FormatsConnectedWithAndWithoutStatStatements_AndOfflineState()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 5, 0, TimeSpan.Zero);
        var engine = new PgMetricsEngine();
        engine.Ingest(MakeRaw(now.AddSeconds(-60), now.AddDays(-2), 100, 0, 10, 990, 0, 1024, 0, 5, 1));
        engine.Ingest(MakeRaw(now, now.AddDays(-2), 700, 6, 20, 1980, 0, 11 * 1024 * 1024, 0, 6, 1));
        var metrics = engine.GetSnapshot();

        var actOff = new PgActivitySnapshot(now, [], [], [], StatStatementsAvailable: false, []);
        var maint = new PgMaintenanceSnapshot(now, 12_345, [new PgTableBloatInfo("public", "messages", 1000, 50, 0.04, null, null)]);
        var backup = new BackupStatusSnapshot(false, true, "未启用", null, null, null);
        var cert = new SslCertStatusSnapshot(true, true, "CN=test", now.AddDays(300), 300, null);

        var (lvlOff, descOff, fieldsOff) = PgPanelBuilder.Build(metrics, actOff, maint, backup, cert, true, null, now);
        Assert.Equal(PanelStatusLevel.Ok, lvlOff);
        Assert.Contains("CONN `", descOff);
        Assert.Equal(9, fieldsOff.Count);
        Assert.Contains(fieldsOff, f => f.Name.Contains("Top 慢 SQL", StringComparison.Ordinal) && f.Value == "扩展未启用");
        Assert.All(fieldsOff, f =>
        {
            Assert.DoesNotContain('`', f.Value);
            Assert.DoesNotContain("```", f.Value);
        });

        var actOn = new PgActivitySnapshot(now, [], [], [], StatStatementsAvailable: true, [new PgTopStatementInfo("SELECT * FROM threads WHERE id = $1", 4200, 8400, 2.0, 99.5)]);
        var (_, _, fieldsOn) = PgPanelBuilder.Build(metrics, actOn, maint, backup, cert, true, null, now);
        Assert.Contains(fieldsOn, f => f.Name.Contains("Top 慢 SQL", StringComparison.Ordinal) && f.Value.Contains("SELECT * FROM threads", StringComparison.Ordinal));

        var (lvlDown, descDown, _) = PgPanelBuilder.Build(metrics, actOn, maint, backup, cert, false, "Connection refused", now);
        Assert.Equal(PanelStatusLevel.Critical, lvlDown);
        Assert.Contains("Connection refused", descDown);
    }

    [Fact]
    public void PgHealthEvaluator_TriggersAndResolvesAll13IncidentDedupeKeys()
    {
        var sink = new RecordingIncidentSink();
        var thresholds = new ThresholdsConfig();
        var evaluator = new PgHealthEvaluator(thresholds, sink);
        var now = DateTimeOffset.UtcNow;

        // 1. db-connect
        evaluator.RecordConnectionFailure(new InvalidOperationException("refused"), new SystemdBriefStatus("LunariumBot.NET.DB.service", "failed", "failed", "exit-code", 3));
        Assert.Equal(("Disconnected", 0), evaluator.CaptureHeartbeatState());

        // 2-6. core metrics trigger: conn-usage, cache-hit, rtt, deadlocks, temp-bytes (and resolve db-connect)
        var badSample = new PgCoreSample(
            MakeRaw(now, now.AddHours(-1), 100, 10, 500, 500, 100 * 1024 * 1024, 1024, 1, 1, 1, totalConn: 230, maxConn: 256, rttMs: 1200),
            ConnectionUsagePercent: 89.8,
            Tps: 10,
            RollbackPercent: 10,
            CacheHitPercent: 80.0,
            TempMbPerMin: 300.0,
            WalMbPerMin: 10.0,
            RequestedCheckpointPercent: 50,
            DeadlockDelta: 2,
            CounterResetDetected: false);
        evaluator.EvaluateCoreMetrics(badSample);
        Assert.Equal(("Connected", 1200), evaluator.CaptureHeartbeatState());

        var goodSample = new PgCoreSample(
            MakeRaw(now.AddMinutes(1), now.AddHours(-1), 200, 10, 501, 2000, 100 * 1024 * 1024, 2048, 1, 2, 1, totalConn: 20, maxConn: 256, rttMs: 5),
            ConnectionUsagePercent: 7.8,
            Tps: 10,
            RollbackPercent: 0,
            CacheHitPercent: 99.5,
            TempMbPerMin: 0.0,
            WalMbPerMin: 1.0,
            RequestedCheckpointPercent: 0,
            DeadlockDelta: 0,
            CounterResetDetected: false);
        evaluator.EvaluateCoreMetrics(goodSample);

        // 7-9. activity trigger & resolve: long-query, idle-tx, lock-wait
        var session = new PgSessionAlertInfo(99, "DataCenter", "active", 90, "SELECT pg_sleep(90)", [42]);
        evaluator.EvaluateActivity(new PgActivitySnapshot(now, [session], [session], [session], true, []));
        evaluator.EvaluateActivity(new PgActivitySnapshot(now, [], [], [], true, []));

        // 10-13. maintenance trigger & resolve: dead-tuples, xid-age, backup, ssl-cert
        var certConfig = new SslCertCheckConfig { Enabled = true, WarnDaysBeforeExpiry = 30, ErrorDaysBeforeExpiry = 7 };
        evaluator.EvaluateMaintenance(
            new PgMaintenanceSnapshot(now, 1_200_000_000, [new PgTableBloatInfo("public", "items", 100_000, 60_000, 0.375, null, null)]),
            new BackupStatusSnapshot(true, false, "目录为空", null, null, null),
            new SslCertStatusSnapshot(true, true, "CN=test", now.AddDays(5), 5, null),
            certConfig);
        evaluator.EvaluateMaintenance(
            new PgMaintenanceSnapshot(now, 10_000, []),
            new BackupStatusSnapshot(true, true, "正常", "b.dump", now, 2048),
            new SslCertStatusSnapshot(true, true, "CN=test", now.AddDays(200), 200, null),
            certConfig);

        string[] expectedKeys =
        [
            "db-connect",
            "pg-conn-usage",
            "pg-cache-hit",
            "pg-rtt",
            "pg-deadlocks",
            "pg-temp-bytes",
            "pg-long-query",
            "pg-idle-tx",
            "pg-lock-wait",
            "pg-dead-tuples",
            "pg-xid-age",
            "pg-backup",
            "pg-ssl-cert",
        ];

        foreach (var key in expectedKeys)
        {
            Assert.Contains(sink.Events, e => e.DedupeKey == key && !e.Resolved);
            Assert.Contains(sink.Events, e => e.DedupeKey == key && e.Resolved);
        }
    }

    [Fact]
    public void LocalArtifactProbe_ChecksBackupFreshness_AndSslCertificateExpiry()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pg-probe-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var probe = new LocalArtifactProbe();
            var now = DateTimeOffset.UtcNow;

            var disabled = probe.CheckBackup(new BackupCheckConfig { Enabled = false }, now);
            Assert.False(disabled.Enabled);
            Assert.True(disabled.Healthy);

            var empty = probe.CheckBackup(new BackupCheckConfig { Enabled = true, Directory = dir }, now);
            Assert.False(empty.Healthy);

            var backupPath = Path.Combine(dir, "db.dump");
            File.WriteAllBytes(backupPath, new byte[2048]);
            File.SetLastWriteTimeUtc(backupPath, now.AddHours(-2).UtcDateTime);
            // 伴生小文件应被忽略，不能覆盖最新 .dump 判定
            File.WriteAllText(Path.Combine(dir, "db.dump.sha256"), "abc");
            File.WriteAllText(Path.Combine(dir, "db.globals.sql"), "-- globals");
            File.WriteAllText(Path.Combine(dir, "meta.json"), "{}");
            var healthy = probe.CheckBackup(new BackupCheckConfig { Enabled = true, Directory = dir, MaxAgeHours = 24, MinSizeBytes = 1024 }, now);
            Assert.True(healthy.Healthy);
            Assert.Equal("db.dump", healthy.LatestFileName);

            var statusPath = Path.Combine(dir, "backup-status.json");
            var missingStatus = probe.CheckBackup(new BackupCheckConfig
            {
                Enabled = true,
                Directory = dir,
                StatusFilePath = statusPath,
                RequireRemoteUpload = true,
                MaxAgeHours = 24,
                MinSizeBytes = 1024,
            }, now);
            Assert.False(missingStatus.Healthy);
            Assert.Equal(false, missingStatus.RemoteUploaded);

            File.WriteAllText(statusPath, $$"""{"lastRunAt":"{{now.AddHours(-2):O}}","success":true,"stage":"done","r2Uploaded":true,"error":null}""");
            var r2Healthy = probe.CheckBackup(new BackupCheckConfig
            {
                Enabled = true,
                Directory = dir,
                StatusFilePath = statusPath,
                RequireRemoteUpload = true,
                MaxAgeHours = 24,
                MinSizeBytes = 1024,
            }, now);
            Assert.True(r2Healthy.Healthy);
            Assert.Equal(true, r2Healthy.RemoteUploaded);
            Assert.Contains("R2 已同步", r2Healthy.Summary, StringComparison.Ordinal);

            var engine = new PgMetricsEngine();
            engine.Ingest(MakeRaw(now, now.AddDays(-1), 100, 0, 10, 990, 0, 1024, 0, 1, 0));
            var (_, _, okFields) = PgPanelBuilder.Build(engine.GetSnapshot(), null, null, r2Healthy, null, true, null, now);
            Assert.Contains(okFields, f => f.Value.Contains("R2✓", StringComparison.Ordinal));

            File.WriteAllText(statusPath, $$"""{"lastRunAt":"{{now.AddHours(-1):O}}","success":true,"stage":"upload","r2Uploaded":false,"error":"network timeout"}""");
            var r2Failed = probe.CheckBackup(new BackupCheckConfig
            {
                Enabled = true,
                Directory = dir,
                StatusFilePath = statusPath,
                RequireRemoteUpload = true,
                MaxAgeHours = 24,
                MinSizeBytes = 1024,
            }, now);
            Assert.False(r2Failed.Healthy);
            Assert.Equal(false, r2Failed.RemoteUploaded);
            var (_, _, failFields) = PgPanelBuilder.Build(engine.GetSnapshot(), null, null, r2Failed, null, true, null, now);
            Assert.Contains(failFields, f => f.Value.Contains("备份 R2 异常", StringComparison.Ordinal));

            File.WriteAllText(statusPath, $$"""{"lastRunAt":"{{now.AddHours(-30):O}}","success":true,"stage":"done","r2Uploaded":true,"error":null}""");
            var r2Stale = probe.CheckBackup(new BackupCheckConfig
            {
                Enabled = true,
                Directory = dir,
                StatusFilePath = statusPath,
                RequireRemoteUpload = true,
                MaxAgeHours = 24,
                MinSizeBytes = 1024,
            }, now);
            Assert.False(r2Stale.Healthy);
            Assert.Contains("备份状态已过期", r2Stale.Summary, StringComparison.Ordinal);

            File.SetLastWriteTimeUtc(backupPath, now.AddHours(-30).UtcDateTime);
            var stale = probe.CheckBackup(new BackupCheckConfig { Enabled = true, Directory = dir, MaxAgeHours = 24, MinSizeBytes = 1024 }, now);
            Assert.False(stale.Healthy);

            // 生成临时自签证书验证读取与到期天数计算
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=pg-test.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddDays(180));
            var certPath = Path.Combine(dir, "server.crt");
            File.WriteAllText(certPath, cert.ExportCertificatePem());

            var certStatus = probe.CheckSslCertificate(new SslCertCheckConfig { Enabled = true, CertificatePath = certPath }, now);
            Assert.True(certStatus.Exists);
            Assert.Null(certStatus.Error);
            Assert.InRange(certStatus.DaysRemaining!.Value, 178, 181);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task PgSqlMonitorService_EndToEndLoopback_RegistersReportsPanelAndShutsDownGracefully()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pg-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var logger = new LoggerBuilder().SetLoggerName($"PgE2E-{Guid.NewGuid():N}").Build();
        try
        {
            await using var server = new FakeHealthServer(logger);
            var tokenPath = Path.Combine(dir, "health.token");
            File.WriteAllText(tokenPath, AuthToken);

            var cfgPath = Path.Combine(dir, "appsettings.json");
            File.WriteAllText(cfgPath, $$"""
                {
                  "HealthConfig": {
                    "Enabled": true,
                    "Host": "127.0.0.1",
                    "Port": {{server.Port}},
                    "AuthTokenFile": "{{tokenPath.Replace("\\", "\\\\")}}",
                    "BotId": "Lunarium.Bot.PgSqlMonitor.Test"
                  },
                  "Database": { "Host": "127.0.0.1", "Port": 52001, "Database": "test", "Username": "ro", "SslMode": "Require" },
                  "Schedule": { "CoreMetricsIntervalSeconds": 60, "ActivityCheckIntervalSeconds": 60, "MaintenanceCheckIntervalMinutes": 60 },
                  "BackupCheck": { "Enabled": false },
                  "SslCertCheck": { "Enabled": false },
                  "Panel": { "PanelId": "pgsql-primary", "Title": "🐘 PG 测试面板" }
                }
                """);

            var configLoader = new ConfigLoader<PgSqlMonitorConfig>(logger, cfgPath);
            var evaluator = new PgHealthEvaluator(configLoader.Value.Thresholds, new DirectSink());
            await using var healthMonitor = new HealthMonitor(
                logger,
                configLoader.Value.HealthConfig,
                evaluator.CaptureHeartbeatState);
            var fakeProbe = new FakePgSqlProbe();
            var fakeArtifact = new FakeLocalArtifactProbe();
            var engine = new PgMetricsEngine();

            var service = new PgSqlMonitorService(logger, configLoader, healthMonitor, fakeProbe, fakeArtifact, engine, evaluator);
            await service.StartAsync(CancellationToken.None);

            await WaitUntilAsync(() => server.Registers.Count >= 1 && server.Panels.Count >= 1 && server.Heartbeats.Count >= 1, TimeSpan.FromSeconds(5));
            Assert.True(server.Registers.TryDequeue(out var reg));
            Assert.Equal("Lunarium.Bot.PgSqlMonitor.Test", reg.BotId);
            Assert.Equal(3, reg.InitialJobs!.Count);

            Assert.True(server.Panels.TryDequeue(out var panel));
            Assert.Equal("pgsql-primary", panel.PanelId);
            Assert.Equal("🐘 PG 测试面板", panel.Title);
            Assert.Equal(PanelStatusLevel.Ok, panel.StatusLevel);

            await service.StopAsync(CancellationToken.None);
            await WaitUntilAsync(() => server.Shutdowns.Count >= 1, TimeSpan.FromSeconds(3));
        }
        finally
        {
            if (logger is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static PgCoreRawSample MakeRaw(
        DateTimeOffset sampledAt,
        DateTimeOffset startTime,
        long xactCommit,
        long xactRollback,
        long blksRead,
        long blksHit,
        long tempBytes,
        long walBytes,
        long deadlocks,
        long cpTimed,
        long cpReq,
        int totalConn = 10,
        int maxConn = 256,
        int rttMs = 5) => new(
            SampledAt: sampledAt,
            RttMs: rttMs,
            ServerVersion: "17.9",
            PostMasterStartTime: startTime,
            DatabaseName: "LunariumBot.NET.DB",
            DatabaseSizeBytes: 4L * 1024 * 1024 * 1024,
            MaxConnections: maxConn,
            TotalConnections: totalConn,
            ActiveConnections: 2,
            IdleConnections: Math.Max(0, totalConn - 2),
            IdleInTxConnections: 0,
            WaitingConnections: 0,
            XactCommit: xactCommit,
            XactRollback: xactRollback,
            BlksRead: blksRead,
            BlksHit: blksHit,
            TempFiles: 0,
            TempBytes: tempBytes,
            Deadlocks: deadlocks,
            CheckpointsTimed: cpTimed,
            CheckpointsRequested: cpReq,
            CheckpointWriteMs: 100,
            CheckpointSyncMs: 5,
            WalBytes: walBytes);

    private static List<ValidationResult> Validate(object target)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(target, new ValidationContext(target), results, validateAllProperties: true);
        return results;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(predicate(), $"条件在 {timeout.TotalSeconds:F1}s 内未满足。");
    }

    private sealed record RecordedIncident(string Category, IncidentSeverity Severity, string DedupeKey, bool Resolved);

    private sealed class RecordingIncidentSink : IPgIncidentSink
    {
        public List<RecordedIncident> Events { get; } = [];

        public void Report(string category, IncidentSeverity severity, string title, string? detail, string dedupeKey) =>
            Events.Add(new RecordedIncident(category, severity, dedupeKey, Resolved: false));

        public void Resolve(string category, string dedupeKey, string title, string? detail = null) =>
            Events.Add(new RecordedIncident(category, IncidentSeverity.Info, dedupeKey, Resolved: true));
    }

    private sealed class DirectSink : IPgIncidentSink
    {
        public void Report(string category, IncidentSeverity severity, string title, string? detail, string dedupeKey) { }
        public void Resolve(string category, string dedupeKey, string title, string? detail = null) { }
    }

    private sealed class FakePgSqlProbe : IPgSqlProbe
    {
        public Task<PgCoreRawSample> ProbeCoreMetricsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(MakeRaw(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(-1), 100, 0, 10, 990, 0, 1024, 0, 1, 0));

        public Task<PgActivitySnapshot> ProbeActivityAndLocksAsync(int longQueryWarnSeconds, int idleInTxWarnSeconds, int lockWaitWarnSeconds, CancellationToken cancellationToken) =>
            Task.FromResult(new PgActivitySnapshot(DateTimeOffset.UtcNow, [], [], [], true, []));

        public Task<PgMaintenanceSnapshot> ProbeMaintenanceAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new PgMaintenanceSnapshot(DateTimeOffset.UtcNow, 5000, []));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLocalArtifactProbe : ILocalArtifactProbe
    {
        public BackupStatusSnapshot CheckBackup(BackupCheckConfig config, DateTimeOffset now) =>
            new(false, true, "未启用", null, null, null);

        public SslCertStatusSnapshot CheckSslCertificate(SslCertCheckConfig config, DateTimeOffset now) =>
            new(false, false, null, null, null, null);

        public Task<SystemdBriefStatus?> ProbeSystemdUnitAsync(string? unitName, CancellationToken cancellationToken) =>
            Task.FromResult<SystemdBriefStatus?>(null);
    }

    private sealed class FakeHealthServer : IAsyncDisposable
    {
        private readonly LocalHttpServer _server;
        public int Port { get; }
        public ConcurrentQueue<BotRegisterRequest> Registers { get; } = new();
        public ConcurrentQueue<HeartbeatRequest> Heartbeats { get; } = new();
        public ConcurrentQueue<PanelReportRequest> Panels { get; } = new();
        public ConcurrentQueue<BotShutdownRequest> Shutdowns { get; } = new();

        public FakeHealthServer(ILogger logger)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            _server = new LocalHttpServer(logger, new LocalHttpServerOptions { Port = Port, AuthToken = AuthToken });
            _server.MapPost(HealthProtoRoutes.Register, HealthProtoJson.Context.BotRegisterRequest, HealthProtoJson.Context.BotRegisterResponse, (req, _) =>
            {
                Registers.Enqueue(req);
                return Task.FromResult(RpcResult<BotRegisterResponse>.Ok(new BotRegisterResponse
                {
                    Success = true,
                    AllocRunId = "run-1",
                    HeartbeatIntervalSeconds = 1,
                    HeartbeatTimeoutSeconds = 10,
                }));
            });
            _server.MapPost(HealthProtoRoutes.Heartbeat, HealthProtoJson.Context.HeartbeatRequest, HealthProtoJson.Context.HealthAckResponse, (req, _) =>
            {
                Heartbeats.Enqueue(req);
                return Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true }));
            });
            _server.MapPost(HealthProtoRoutes.JobStart, HealthProtoJson.Context.JobStartRequest, HealthProtoJson.Context.HealthAckResponse, (_, _) =>
                Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true })));
            _server.MapPost(HealthProtoRoutes.JobFinish, HealthProtoJson.Context.JobFinishRequest, HealthProtoJson.Context.HealthAckResponse, (_, _) =>
                Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true })));
            _server.MapPost(HealthProtoRoutes.Incident, HealthProtoJson.Context.IncidentReportRequest, HealthProtoJson.Context.HealthAckResponse, (_, _) =>
                Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true })));
            _server.MapPost(HealthProtoRoutes.Panel, HealthProtoJson.Context.PanelReportRequest, HealthProtoJson.Context.HealthAckResponse, (req, _) =>
            {
                Panels.Enqueue(req);
                return Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true }));
            });
            _server.MapPost(HealthProtoRoutes.Shutdown, HealthProtoJson.Context.BotShutdownRequest, HealthProtoJson.Context.HealthAckResponse, (req, _) =>
            {
                Shutdowns.Enqueue(req);
                return Task.FromResult(RpcResult<HealthAckResponse>.Ok(new HealthAckResponse { Accepted = true }));
            });
            _server.Start();
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }
}
