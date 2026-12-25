using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Bot.Moderation.Jobs;

/// <summary>周期将超过保留期的活跃终态风控单据移动到归档目录。</summary>
public sealed class ModerationCaseArchiveJob : IAsyncJob
{
    internal const string JobName = "历史单据归档";

    private static readonly TimeSpan TerminalRetention = TimeSpan.FromDays(7);

    private readonly ILogger _logger;
    private readonly ModerationCaseStore _caseStore;
    private readonly LunariumScheduler? _scheduler;
    private readonly IModerationHealthReporter _healthReporter;

    public ModerationCaseArchiveJob(ILogger logger, ModerationCaseStore caseStore)
        : this(logger, caseStore, scheduler: null, healthReporter: null)
    {
    }

    internal ModerationCaseArchiveJob(
        ILogger logger,
        ModerationCaseStore caseStore,
        LunariumScheduler? scheduler,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Jobs.ModerationCaseArchiveJob");
        _caseStore = caseStore;
        _scheduler = scheduler;
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
    }

    public async Task ExecuteAsync()
    {
        await _healthReporter.RunScheduledJobAsync(
            _scheduler,
            async ctx =>
            {
                var (archived, failed) = await _caseStore.ArchiveTerminalCasesWithStatsAsync(
                    DateTimeOffset.UtcNow, TerminalRetention);
                if (failed > 0)
                {
                    ctx.SetSummary($"归档 {archived} 单 · 失败 {failed} 单");
                    ctx.MarkFailed($"有 {failed} 张终态单据归档失败", important: false);
                }
                else
                {
                    ctx.SetSummary($"归档 {archived} 单");
                }

                if (archived > 0)
                {
                    _logger.Info("风控历史单据归档完成: Archived={Archived}", archived);
                }
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromMinutes(3),
                GracePeriod = TimeSpan.FromMinutes(3),
                ImportantOnFailure = false,
            },
            fallbackJobId: JobName);
    }
}
