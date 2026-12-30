using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Bot.Moderation.Jobs;

/// <summary>周期清理超期论坛消息缓存与 AI 放行冷却记录，巡检关闭超时待审单据，并在有变更时触发落盘。</summary>
public sealed class CacheMaintenanceJob : IAsyncJob
{
    internal const string JobName = "消息缓存维护";

    private readonly ILogger _logger;
    private readonly ModerationWorkflowService _workflow;
    private readonly LunariumScheduler? _scheduler;
    private readonly IModerationHealthReporter _healthReporter;

    public CacheMaintenanceJob(ILogger logger, ModerationWorkflowService workflow)
        : this(logger, workflow, scheduler: null, healthReporter: null)
    {
    }

    internal CacheMaintenanceJob(
        ILogger logger,
        ModerationWorkflowService workflow,
        LunariumScheduler? scheduler,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Jobs.CacheMaintenanceJob");
        _workflow = workflow;
        _scheduler = scheduler;
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
    }

    public async Task ExecuteAsync()
    {
        await _healthReporter.RunScheduledJobAsync(
            _scheduler,
            async ctx =>
            {
                var (prunedMessages, removedCooldowns, expiredCases) = await _workflow.RunCacheMaintenanceOnceAsync();
                ctx.SetSummary($"清理消息 {prunedMessages} 条 · 过期冷却 {removedCooldowns} 条 · 超时关单 {expiredCases} 单");
                if (prunedMessages > 0 || removedCooldowns > 0 || expiredCases > 0)
                {
                    _logger.Info(
                        "论坛消息缓存维护完成: PrunedMessages={PrunedMessages}, RemovedCooldowns={RemovedCooldowns}, ExpiredCases={ExpiredCases}",
                        prunedMessages, removedCooldowns, expiredCases);
                }
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromMinutes(2),
                GracePeriod = TimeSpan.FromMinutes(3),
                ImportantOnFailure = false,
            },
            fallbackJobId: JobName);
    }
}
