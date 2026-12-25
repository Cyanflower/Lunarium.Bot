using Discord;
using Discord.Interactions;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.HealthMonitor.Dashboard;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.AppInteraction;

/// <summary>
/// 宿主机展示板底部按钮处理器。
/// 每次回调均执行二次鉴权且标注 <c>ignoreGroupNames: true</c>（遵循 <c>project_style.md §4.1 &amp; §4.3</c>）。
/// </summary>
public sealed class MonitorButtonModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<HealthMonitorConfig> _configLoader;
    private readonly HealthEvaluator _evaluator;
    private readonly DashboardRenderer _dashboard;

    public MonitorButtonModule(
        ILogger logger,
        ConfigLoader<HealthMonitorConfig> configLoader,
        HealthEvaluator evaluator,
        DashboardRenderer dashboard)
    {
        _logger = logger.ForContext("AppInteraction.MonitorButtonModule");
        _configLoader = configLoader;
        _evaluator = evaluator;
        _dashboard = dashboard;
    }

    [ComponentInteraction(DashboardCustomIds.RefreshAll, ignoreGroupNames: true)]
    public async Task RefreshAllAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        if (!await EnsureMaintainerAsync())
        {
            return;
        }

        await _evaluator.EvaluateOnceAsync(CancellationToken.None);
        await _dashboard.RefreshAllAsync(CancellationToken.None);

        track.Info("按钮触发刷新监控面板: ActorId={ActorId}", Context.User.Id);
        await FollowupAsync(
            components: MessagePrefab.OperateSuccess("已完成巡检并刷新展示板。"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    private async Task<bool> EnsureMaintainerAsync()
    {
        var failure = await RuleEngine.ValidateAsync(
            Context,
            new BaseRuleSet.RequireMaintainer(_configLoader.Value.DeployerConfig.GetMaintainerIds()));

        if (failure is null)
        {
            return true;
        }

        await FollowupAsync(
            components: failure,
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
        return false;
    }
}
