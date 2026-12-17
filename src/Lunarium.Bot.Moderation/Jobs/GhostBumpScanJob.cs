using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Logging;
using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Bot.Moderation.Jobs;

/// <summary>周期巡检已到 10 分钟观察期的幽灵顶帖候选，并入队触发预审。</summary>
public sealed class GhostBumpScanJob : IJob
{
    private readonly ILogger _logger;
    private readonly ModerationWorkflowService _workflow;

    public GhostBumpScanJob(ILogger logger, ModerationWorkflowService workflow)
    {
        _logger = logger.ForContext("Jobs.GhostBumpScanJob");
        _workflow = workflow;
    }

    public void Execute()
    {
        var triggered = _workflow.RunGhostScanOnce();
        if (triggered > 0)
        {
            _logger.Info("幽灵顶帖巡检完成: Triggered={Triggered}", triggered);
        }
    }
}
