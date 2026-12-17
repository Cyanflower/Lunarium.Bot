using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Logging;
using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Bot.Moderation.Jobs;

/// <summary>周期清理超期论坛消息缓存与 AI 放行冷却记录，并在有变更时触发落盘。</summary>
public sealed class CacheMaintenanceJob : IAsyncJob
{
    private readonly ILogger _logger;
    private readonly ModerationWorkflowService _workflow;

    public CacheMaintenanceJob(ILogger logger, ModerationWorkflowService workflow)
    {
        _logger = logger.ForContext("Jobs.CacheMaintenanceJob");
        _workflow = workflow;
    }

    public async Task ExecuteAsync()
    {
        var (prunedMessages, removedCooldowns) = await _workflow.RunCacheMaintenanceOnceAsync();
        if (prunedMessages > 0 || removedCooldowns > 0)
        {
            _logger.Info(
                "论坛消息缓存维护完成: PrunedMessages={PrunedMessages}, RemovedCooldowns={RemovedCooldowns}",
                prunedMessages, removedCooldowns);
        }
    }
}
