using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Logging;
using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Bot.Moderation.Jobs;

/// <summary>周期将超过保留期的活跃终态风控单据移动到归档目录。</summary>
public sealed class ModerationCaseArchiveJob : IAsyncJob
{
    private static readonly TimeSpan TerminalRetention = TimeSpan.FromDays(7);

    private readonly ILogger _logger;
    private readonly ModerationCaseStore _caseStore;

    public ModerationCaseArchiveJob(ILogger logger, ModerationCaseStore caseStore)
    {
        _logger = logger.ForContext("Jobs.ModerationCaseArchiveJob");
        _caseStore = caseStore;
    }

    public async Task ExecuteAsync()
    {
        var archived = await _caseStore.ArchiveTerminalCasesAsync(DateTimeOffset.UtcNow, TerminalRetention);
        if (archived > 0)
        {
            _logger.Info("风控历史单据归档完成: Archived={Archived}", archived);
        }
    }
}
