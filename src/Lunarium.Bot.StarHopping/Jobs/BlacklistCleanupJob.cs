using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Bot.StarHopping.Jobs;

/// <summary>周期清理已过期的黑名单条目。</summary>
public sealed class BlacklistCleanupJob : IAsyncJob
{
    internal const string JobName = "黑名单过期清理";

    private readonly ILogger _logger;
    private readonly BlacklistService _blacklistService;
    private readonly LunariumScheduler? _scheduler;
    private readonly HealthMonitor? _healthMonitor;

    public BlacklistCleanupJob(ILogger logger, BlacklistService blacklistService)
        : this(logger, blacklistService, scheduler: null, healthMonitor: null)
    {
    }

    internal BlacklistCleanupJob(
        ILogger logger,
        BlacklistService blacklistService,
        LunariumScheduler? scheduler,
        HealthMonitor? healthMonitor)
    {
        _logger = logger.ForContext("Jobs.BlacklistCleanupJob");
        _blacklistService = blacklistService;
        _scheduler = scheduler;
        _healthMonitor = healthMonitor;
    }

    public async Task ExecuteAsync()
    {
        if (_healthMonitor is not null && _scheduler is not null)
        {
            await _healthMonitor.RunScheduledJobAsync(
                _scheduler,
                async ctx =>
                {
                    var removed = await RunCoreAsync();
                    ctx.SetSummary($"清理过期黑名单 {removed} 条");
                },
                new HealthJobOptions
                {
                    DisplayName = JobName,
                    Timeout = TimeSpan.FromMinutes(1),
                    GracePeriod = TimeSpan.FromMinutes(3),
                    ImportantOnFailure = false,
                },
                fallbackJobId: JobName);
            return;
        }

        await RunCoreAsync();
    }

    private async Task<int> RunCoreAsync()
    {
        var removed = await _blacklistService.RemoveExpiredAsync(DateTimeOffset.UtcNow);
        if (removed > 0)
        {
            _logger.Info("黑名单过期清理完成: Removed={Removed}", removed);
        }

        return removed;
    }
}
