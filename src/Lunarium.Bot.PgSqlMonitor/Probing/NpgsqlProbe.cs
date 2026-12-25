using System.Diagnostics;
using Lunarium.Bot.PgSqlMonitor.Model;
using Lunarium.Logging;
using Npgsql;

namespace Lunarium.Bot.PgSqlMonitor.Probing;

/// <summary>
/// 基于 <see cref="NpgsqlDataSource"/> 的超轻量只读探针（<c>MaxPoolSize = 2</c>，单条查询超时 5s）。
/// 全程仅访问 PG 内置共享内存视图，不读写任何业务表。
/// </summary>
internal sealed class NpgsqlProbe : IPgSqlProbe
{
    private const string SqlPing = "SELECT 1;";

    private const string SqlCoreMetrics = """
        SELECT
            current_setting('server_version') AS server_version,
            pg_postmaster_start_time() AS start_time,
            current_database() AS db_name,
            pg_database_size(current_database()) AS db_size_bytes,
            current_setting('max_connections')::int AS max_connections,
            COALESCE(act.total_conn, 0)::int AS total_conn,
            COALESCE(act.active_conn, 0)::int AS active_conn,
            COALESCE(act.idle_conn, 0)::int AS idle_conn,
            COALESCE(act.idle_in_tx_conn, 0)::int AS idle_in_tx_conn,
            COALESCE(act.waiting_conn, 0)::int AS waiting_conn,
            d.xact_commit,
            d.xact_rollback,
            d.blks_read,
            d.blks_hit,
            d.temp_files,
            d.temp_bytes,
            d.deadlocks
        FROM pg_stat_database d
        CROSS JOIN (
            SELECT
                count(*) AS total_conn,
                count(*) FILTER (WHERE state = 'active') AS active_conn,
                count(*) FILTER (WHERE state = 'idle') AS idle_conn,
                count(*) FILTER (WHERE state LIKE 'idle in transaction%') AS idle_in_tx_conn,
                count(*) FILTER (WHERE wait_event_type = 'Lock') AS waiting_conn
            FROM pg_stat_activity
        ) act
        WHERE d.datname = current_database();
        """;

    private const string SqlCheckpointerPg17 = """
        SELECT num_timed, num_requested, write_time, sync_time
        FROM pg_stat_checkpointer;
        """;

    private const string SqlWalStats = """
        SELECT wal_bytes
        FROM pg_stat_wal;
        """;

    private const string SqlActivitySessions = """
        SELECT
            pid,
            COALESCE(application_name, '') AS application_name,
            COALESCE(state, '') AS state,
            COALESCE(EXTRACT(EPOCH FROM (now() - query_start)), 0)::float8 AS query_seconds,
            COALESCE(EXTRACT(EPOCH FROM (now() - state_change)), 0)::float8 AS state_seconds,
            LEFT(regexp_replace(COALESCE(query, ''), '\s+', ' ', 'g'), 160) AS query_snippet,
            pg_blocking_pids(pid) AS blocking_pids
        FROM pg_stat_activity
        WHERE pid <> pg_backend_pid()
          AND backend_type = 'client backend'
          AND (
              (state = 'active' AND query_start IS NOT NULL AND now() - query_start >= make_interval(secs => @longQuerySecs))
              OR (state LIKE 'idle in transaction%' AND state_change IS NOT NULL AND now() - state_change >= make_interval(secs => @idleTxSecs))
              OR (wait_event_type = 'Lock' AND state_change IS NOT NULL AND now() - state_change >= make_interval(secs => @lockWaitSecs))
          )
        ORDER BY GREATEST(
            COALESCE(EXTRACT(EPOCH FROM (now() - query_start)), 0),
            COALESCE(EXTRACT(EPOCH FROM (now() - state_change)), 0)
        ) DESC
        LIMIT 20;
        """;

    private const string SqlCheckStatStatements = """
        SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_stat_statements');
        """;

    private const string SqlTopStatements = """
        SELECT
            LEFT(regexp_replace(COALESCE(query, ''), '\s+', ' ', 'g'), 120) AS fingerprint,
            calls,
            total_exec_time,
            mean_exec_time,
            CASE
                WHEN (shared_blks_hit + shared_blks_read) > 0
                THEN (shared_blks_hit::float8 * 100.0) / (shared_blks_hit + shared_blks_read)
                ELSE NULL
            END AS cache_hit_pct
        FROM pg_stat_statements
        WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
          AND calls > 0
        ORDER BY total_exec_time DESC
        LIMIT 3;
        """;

    private const string SqlMaintenanceXid = """
        SELECT COALESCE(MAX(age(datfrozenxid)), 0)::bigint
        FROM pg_database
        WHERE datallowconn;
        """;

    private const string SqlTopDeadTables = """
        SELECT
            schemaname,
            relname,
            n_live_tup,
            n_dead_tup,
            CASE
                WHEN (n_live_tup + n_dead_tup) > 0
                THEN n_dead_tup::float8 / (n_live_tup + n_dead_tup)
                ELSE 0.0
            END AS dead_ratio,
            last_autovacuum,
            last_vacuum
        FROM pg_stat_user_tables
        WHERE n_dead_tup > 0
        ORDER BY n_dead_tup DESC
        LIMIT 5;
        """;

    private readonly ILogger _logger;
    private readonly NpgsqlDataSource _dataSource;
    private readonly int _commandTimeoutSeconds;
    private bool _checkpointerSupported = true;
    private bool _walStatsSupported = true;
    private bool? _statStatementsEnabled;
    private bool _statStatementsLoggedUnavailable;
    private DateTimeOffset _lastStatStatementsProbeAt = DateTimeOffset.MinValue;

    public NpgsqlProbe(ILogger logger, DatabaseConfig config)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(config);

        _logger = logger.ForContext("Probing.Npgsql");
        _commandTimeoutSeconds = Math.Clamp(config.CommandTimeoutSeconds, 1, 60);

        var password = config.ResolvePassword(_logger);
        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException(
                $"未找到 PostgreSQL 监控密码，请配置 Database.PasswordFile 或设置环境变量 {config.PasswordEnvVar ?? DatabaseConfig.DefaultPasswordEnvVar}。");
        }

        // Npgsql 11 不允许 TrustServerCertificate 与部分 SslMode 混用；自签证书场景直接用 SslMode.Require。
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = config.Host.Trim(),
            Port = config.Port,
            Database = config.Database.Trim(),
            Username = config.Username.Trim(),
            Password = password,
            SslMode = config.ParseSslMode(),
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 2,
            ConnectionIdleLifetime = 60,
            Timeout = Math.Clamp(config.ConnectTimeoutSeconds, 1, 60),
            CommandTimeout = _commandTimeoutSeconds,
            ApplicationName = "Lunarium.Bot.PgSqlMonitor",
        };

        _dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
    }

    public async Task<PgCoreRawSample> ProbeCoreMetricsAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        var sw = Stopwatch.StartNew();
        await using (var pingCmd = CreateCommand(conn, SqlPing))
        {
            await pingCmd.ExecuteScalarAsync(cancellationToken);
        }

        sw.Stop();
        var rttMs = (int)Math.Clamp(sw.ElapsedMilliseconds, 0, int.MaxValue);

        string serverVersion;
        DateTimeOffset? startTime;
        string dbName;
        long dbSize;
        int maxConn, totalConn, activeConn, idleConn, idleInTxConn, waitingConn;
        long xactCommit, xactRollback, blksRead, blksHit, tempFiles, tempBytes, deadlocks;

        await using (var cmd = CreateCommand(conn, SqlCoreMetrics))
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("查询 pg_stat_database 未返回当前数据库记录。");
            }

            serverVersion = reader.GetString(0);
            startTime = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
            dbName = reader.GetString(2);
            dbSize = reader.GetInt64(3);
            maxConn = reader.GetInt32(4);
            totalConn = reader.GetInt32(5);
            activeConn = reader.GetInt32(6);
            idleConn = reader.GetInt32(7);
            idleInTxConn = reader.GetInt32(8);
            waitingConn = reader.GetInt32(9);
            xactCommit = reader.GetInt64(10);
            xactRollback = reader.GetInt64(11);
            blksRead = reader.GetInt64(12);
            blksHit = reader.GetInt64(13);
            tempFiles = reader.GetInt64(14);
            tempBytes = reader.GetInt64(15);
            deadlocks = reader.GetInt64(16);
        }

        long? checkpointsTimed = null;
        long? checkpointsRequested = null;
        double? checkpointWriteMs = null;
        double? checkpointSyncMs = null;

        if (_checkpointerSupported)
        {
            try
            {
                await using var cpCmd = CreateCommand(conn, SqlCheckpointerPg17);
                await using var reader = await cpCmd.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    checkpointsTimed = reader.GetInt64(0);
                    checkpointsRequested = reader.GetInt64(1);
                    checkpointWriteMs = reader.GetDouble(2);
                    checkpointSyncMs = reader.GetDouble(3);
                }
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InsufficientPrivilege)
            {
                _checkpointerSupported = false;
                _logger.Warning(ex, "pg_stat_checkpointer 不可用，已自动跳过检查点指标采集");
            }
        }

        long? walBytes = null;
        if (_walStatsSupported)
        {
            try
            {
                await using var walCmd = CreateCommand(conn, SqlWalStats);
                var scalar = await walCmd.ExecuteScalarAsync(cancellationToken);
                if (scalar is not null and not DBNull)
                {
                    walBytes = Convert.ToInt64(scalar);
                }
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InsufficientPrivilege)
            {
                _walStatsSupported = false;
                _logger.Warning(ex, "pg_stat_wal 不可用，已自动跳过 WAL 速率采集");
            }
        }

        return new PgCoreRawSample(
            SampledAt: DateTimeOffset.UtcNow,
            RttMs: rttMs,
            ServerVersion: serverVersion,
            PostMasterStartTime: startTime,
            DatabaseName: dbName,
            DatabaseSizeBytes: dbSize,
            MaxConnections: maxConn,
            TotalConnections: totalConn,
            ActiveConnections: activeConn,
            IdleConnections: idleConn,
            IdleInTxConnections: idleInTxConn,
            WaitingConnections: waitingConn,
            XactCommit: xactCommit,
            XactRollback: xactRollback,
            BlksRead: blksRead,
            BlksHit: blksHit,
            TempFiles: tempFiles,
            TempBytes: tempBytes,
            Deadlocks: deadlocks,
            CheckpointsTimed: checkpointsTimed,
            CheckpointsRequested: checkpointsRequested,
            CheckpointWriteMs: checkpointWriteMs,
            CheckpointSyncMs: checkpointSyncMs,
            WalBytes: walBytes);
    }

    public async Task<PgActivitySnapshot> ProbeActivityAndLocksAsync(
        int longQueryWarnSeconds,
        int idleInTxWarnSeconds,
        int lockWaitWarnSeconds,
        CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        var longQueries = new List<PgSessionAlertInfo>();
        var idleInTx = new List<PgSessionAlertInfo>();
        var lockWaiters = new List<PgSessionAlertInfo>();

        await using (var cmd = CreateCommand(conn, SqlActivitySessions))
        {
            cmd.Parameters.AddWithValue("longQuerySecs", (double)Math.Max(1, longQueryWarnSeconds));
            cmd.Parameters.AddWithValue("idleTxSecs", (double)Math.Max(1, idleInTxWarnSeconds));
            cmd.Parameters.AddWithValue("lockWaitSecs", (double)Math.Max(1, lockWaitWarnSeconds));

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var pid = reader.GetInt32(0);
                var appName = reader.GetString(1);
                var state = reader.GetString(2);
                var querySecs = reader.GetDouble(3);
                var stateSecs = reader.GetDouble(4);
                var snippet = reader.GetString(5);
                var blockingPids = reader.IsDBNull(6) ? [] : reader.GetFieldValue<int[]>(6);

                if (blockingPids.Length > 0)
                {
                    lockWaiters.Add(new PgSessionAlertInfo(pid, appName, state, Math.Max(0, stateSecs), snippet, blockingPids));
                }

                if (string.Equals(state, "active", StringComparison.OrdinalIgnoreCase) && querySecs >= longQueryWarnSeconds)
                {
                    longQueries.Add(new PgSessionAlertInfo(pid, appName, state, Math.Max(0, querySecs), snippet, blockingPids));
                }
                else if (state.StartsWith("idle in transaction", StringComparison.OrdinalIgnoreCase) && stateSecs >= idleInTxWarnSeconds)
                {
                    idleInTx.Add(new PgSessionAlertInfo(pid, appName, state, Math.Max(0, stateSecs), snippet, blockingPids));
                }
            }
        }

        var now = DateTimeOffset.UtcNow;
        var shouldRecheckExtension = _statStatementsEnabled is null
            || (_statStatementsEnabled == false && now - _lastStatStatementsProbeAt >= TimeSpan.FromMinutes(10));
        if (shouldRecheckExtension)
        {
            _lastStatStatementsProbeAt = now;
            await using var checkCmd = CreateCommand(conn, SqlCheckStatStatements);
            var exists = await checkCmd.ExecuteScalarAsync(cancellationToken) is true;
            _statStatementsEnabled = exists;
            if (exists)
            {
                _logger.Info("检测到 pg_stat_statements 扩展已启用，开启 Top 慢 SQL 指纹采集");
                _statStatementsLoggedUnavailable = false;
            }
            else if (!_statStatementsLoggedUnavailable)
            {
                _logger.Info("未检测到 pg_stat_statements 扩展，已自动跳过慢 SQL 聚合采集");
                _statStatementsLoggedUnavailable = true;
            }
        }

        var topStatements = new List<PgTopStatementInfo>();
        if (_statStatementsEnabled == true)
        {
            try
            {
                await using var stmtCmd = CreateCommand(conn, SqlTopStatements);
                await using var reader = await stmtCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    topStatements.Add(new PgTopStatementInfo(
                        QueryFingerprint: reader.GetString(0),
                        Calls: reader.GetInt64(1),
                        TotalExecMs: reader.GetDouble(2),
                        MeanExecMs: reader.GetDouble(3),
                        CacheHitPercent: reader.IsDBNull(4) ? null : reader.GetDouble(4)));
                }
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.ObjectNotInPrerequisiteState or PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InsufficientPrivilege)
            {
                _statStatementsEnabled = false;
                _lastStatStatementsProbeAt = now;
                _logger.Warning(ex, "查询 pg_stat_statements 失败，暂降级跳过");
            }
        }

        return new PgActivitySnapshot(
            CheckedAt: now,
            LongQueries: longQueries,
            IdleInTransactions: idleInTx,
            LockWaiters: lockWaiters,
            StatStatementsAvailable: _statStatementsEnabled == true,
            TopStatements: topStatements);
    }

    public async Task<PgMaintenanceSnapshot> ProbeMaintenanceAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        long maxXidAge = 0;
        await using (var xidCmd = CreateCommand(conn, SqlMaintenanceXid))
        {
            var scalar = await xidCmd.ExecuteScalarAsync(cancellationToken);
            if (scalar is not null and not DBNull)
            {
                maxXidAge = Convert.ToInt64(scalar);
            }
        }

        var deadTables = new List<PgTableBloatInfo>();
        await using (var tableCmd = CreateCommand(conn, SqlTopDeadTables))
        await using (var reader = await tableCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                deadTables.Add(new PgTableBloatInfo(
                    SchemaName: reader.GetString(0),
                    TableName: reader.GetString(1),
                    LiveTuples: reader.GetInt64(2),
                    DeadTuples: reader.GetInt64(3),
                    DeadRatio: reader.GetDouble(4),
                    LastAutoVacuumAt: reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                    LastVacuumAt: reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6)));
            }
        }

        return new PgMaintenanceSnapshot(
            CheckedAt: DateTimeOffset.UtcNow,
            MaxXidAge: maxXidAge,
            TopDeadTables: deadTables);
    }

    public async ValueTask DisposeAsync()
    {
        await _dataSource.DisposeAsync();
    }

    private NpgsqlCommand CreateCommand(NpgsqlConnection connection, string sql)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = _commandTimeoutSeconds;
        return cmd;
    }
}
