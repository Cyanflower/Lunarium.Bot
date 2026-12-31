using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.Services;

/// <summary>
/// 记录黑名单文档持久化失败并上报健康事件；
/// 供 <see cref="BlacklistService"/> 在显式刷盘后判断本次写盘是否发生失败。
/// </summary>
public sealed class BlacklistPersistenceMonitor
{
    private const string IncidentCategory = "Storage";
    private const string IncidentKey = "starhopping-blacklist-store";

    private readonly ILogger _logger;
    private readonly HealthMonitor? _healthMonitor;
    private long _failureCount;
    private int _incidentActive;

    public BlacklistPersistenceMonitor(ILogger logger, HealthMonitor? healthMonitor = null)
    {
        _logger = logger.ForContext("Services.BlacklistPersistence");
        _healthMonitor = healthMonitor;
    }

    /// <summary>累计的持久化失败次数；用于判断一次刷盘期间是否发生失败。</summary>
    public long FailureCount => Interlocked.Read(ref _failureCount);

    public void OnStorageError(Exception ex)
    {
        Interlocked.Increment(ref _failureCount);
        _logger.Error(ex, "黑名单文档持久化失败");

        if (Interlocked.Exchange(ref _incidentActive, 1) == 0)
        {
            _healthMonitor?.ReportIncident(
                IncidentCategory,
                IncidentSeverity.Error,
                "黑名单文档持久化失败",
                $"{ex.GetType().Name}: {ex.Message}",
                IncidentKey);
        }
    }

    public void ReportPersisted()
    {
        if (Interlocked.Exchange(ref _incidentActive, 0) == 1)
        {
            _healthMonitor?.ResolveIncident(
                IncidentCategory,
                IncidentKey,
                "黑名单文档持久化已恢复");
        }
    }
}
