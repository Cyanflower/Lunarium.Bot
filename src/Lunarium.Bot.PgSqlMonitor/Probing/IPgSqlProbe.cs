namespace Lunarium.Bot.PgSqlMonitor.Probing;

/// <summary>PostgreSQL 只读监控探针端口（便于单元测试完全隔离真实数据库）。</summary>
internal interface IPgSqlProbe : IAsyncDisposable
{
    Task<PgCoreRawSample> ProbeCoreMetricsAsync(CancellationToken cancellationToken);

    Task<PgActivitySnapshot> ProbeActivityAndLocksAsync(
        int longQueryWarnSeconds,
        int idleInTxWarnSeconds,
        int lockWaitWarnSeconds,
        CancellationToken cancellationToken);

    Task<PgMaintenanceSnapshot> ProbeMaintenanceAsync(CancellationToken cancellationToken);
}
