using Lunarium.Bot.DataCenter.DataFetcher;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.Framework.Health;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Bot.DataCenter.Scheduler;

public class SyncMembersAndRolesJob : IAsyncJob
{
    internal const string JobName = "用户信息与身份组同步";

    private readonly ILogger _logger;
    private readonly MembersScanner _scanner;
    private readonly LunariumScheduler? _scheduler;
    private readonly IDataCenterHealthReporter _healthReporter;

    public SyncMembersAndRolesJob(ILogger logger, MembersScanner scanner)
        : this(logger, scanner, null, null)
    {
    }

    internal SyncMembersAndRolesJob(
        ILogger logger,
        MembersScanner scanner,
        LunariumScheduler? scheduler = null,
        IDataCenterHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("SyncMembersAndRolesJob");
        _scanner = scanner;
        _scheduler = scheduler;
        _healthReporter = healthReporter ?? NullDataCenterHealthReporter.Instance;
    }

    public async Task ExecuteAsync()
    {
        await _healthReporter.RunScheduledJobAsync(
            _scheduler,
            async ctx =>
            {
                try
                {
                    _logger.Info("开始定时扫描成员与身份组");
                    var (_, guilds, roles, members) = await _scanner.SyncScanWithSummaryAsync();
                    ctx.SetSummary($"服 {guilds} · 身份组 {roles} · 成员 {members}");
                    _logger.Info("成员与身份组定时扫描完成");
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "SyncMembersAndRolesJob 执行时发生未处理的异常:");
                    throw;
                }
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromMinutes(30),
                GracePeriod = TimeSpan.FromMinutes(5),
                ImportantOnFailure = true,
            },
            fallbackJobId: JobName);
    }
}
