namespace Lunarium.Bot.PgSqlMonitor.Probing;

/// <summary>单次核心性能采样原始数据（来自只读系统视图）。</summary>
public sealed record PgCoreRawSample(
    DateTimeOffset SampledAt,
    int RttMs,
    string ServerVersion,
    DateTimeOffset? PostMasterStartTime,
    string DatabaseName,
    long DatabaseSizeBytes,
    int MaxConnections,
    int TotalConnections,
    int ActiveConnections,
    int IdleConnections,
    int IdleInTxConnections,
    int WaitingConnections,
    long XactCommit,
    long XactRollback,
    long BlksRead,
    long BlksHit,
    long TempFiles,
    long TempBytes,
    long Deadlocks,
    long? CheckpointsTimed,
    long? CheckpointsRequested,
    double? CheckpointWriteMs,
    double? CheckpointSyncMs,
    long? WalBytes);

/// <summary>活跃超长查询、长事务或锁阻塞会话记录。</summary>
public sealed record PgSessionAlertInfo(
    int Pid,
    string ApplicationName,
    string State,
    double DurationSeconds,
    string QuerySnippet,
    IReadOnlyList<int> BlockingPids);

/// <summary><c>pg_stat_statements</c> Top 热点 SQL 摘要。</summary>
public sealed record PgTopStatementInfo(
    string QueryFingerprint,
    long Calls,
    double TotalExecMs,
    double MeanExecMs,
    double? CacheHitPercent);

/// <summary>短周期活动与锁阻塞巡检结果。</summary>
public sealed record PgActivitySnapshot(
    DateTimeOffset CheckedAt,
    IReadOnlyList<PgSessionAlertInfo> LongQueries,
    IReadOnlyList<PgSessionAlertInfo> IdleInTransactions,
    IReadOnlyList<PgSessionAlertInfo> LockWaiters,
    bool StatStatementsAvailable,
    IReadOnlyList<PgTopStatementInfo> TopStatements);

/// <summary>表死元组膨胀快照。</summary>
public sealed record PgTableBloatInfo(
    string SchemaName,
    string TableName,
    long LiveTuples,
    long DeadTuples,
    double DeadRatio,
    DateTimeOffset? LastAutoVacuumAt,
    DateTimeOffset? LastVacuumAt);

/// <summary>低频维护巡检结果。</summary>
public sealed record PgMaintenanceSnapshot(
    DateTimeOffset CheckedAt,
    long MaxXidAge,
    IReadOnlyList<PgTableBloatInfo> TopDeadTables);

/// <summary>备份新鲜度与远端同步状态探测结果。</summary>
public sealed record BackupStatusSnapshot(
    bool Enabled,
    bool Healthy,
    string Summary,
    string? LatestFileName,
    DateTimeOffset? LatestModifiedAt,
    long? LatestSizeBytes,
    bool? RemoteUploaded = null);

/// <summary>SSL 公钥证书有效期探测结果。</summary>
public sealed record SslCertStatusSnapshot(
    bool Enabled,
    bool Exists,
    string? Subject,
    DateTimeOffset? NotAfter,
    double? DaysRemaining,
    string? Error);

/// <summary>连库失败时的只读 systemd 诊断摘要。</summary>
public sealed record SystemdBriefStatus(
    string UnitName,
    string ActiveState,
    string SubState,
    string Result,
    int NRestarts);
