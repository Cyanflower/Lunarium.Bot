using Discord;
using Discord.Interactions;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.HealthMonitor.Dashboard;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Probing;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.AppInteraction;

/// <summary>
/// 宿主机面板与 Bot 卡片底部按钮处理器。
/// 每次回调均执行二次鉴权且标注 <c>ignoreGroupNames: true</c>（遵循 <c>project_style.md §4.1 &amp; §4.3</c>）。
/// </summary>
public sealed class MonitorButtonModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ILogger _auditLogger;
    private readonly ConfigLoader<HealthMonitorConfig> _configLoader;
    private readonly BotRegistryService _registry;
    private readonly HealthEvaluator _evaluator;
    private readonly DashboardRenderer _dashboard;
    private readonly SystemdProbe _systemdProbe;

    public MonitorButtonModule(
        ILogger logger,
        ConfigLoader<HealthMonitorConfig> configLoader,
        BotRegistryService registry,
        HealthEvaluator evaluator,
        DashboardRenderer dashboard,
        SystemdProbe systemdProbe)
    {
        _logger = logger.ForContext("AppInteraction.MonitorButtonModule");
        _auditLogger = logger.ForContext("Audit");
        _configLoader = configLoader;
        _registry = registry;
        _evaluator = evaluator;
        _dashboard = dashboard;
        _systemdProbe = systemdProbe;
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

    [ComponentInteraction(DashboardCustomIds.ProbePrefix + "*", ignoreGroupNames: true)]
    public async Task ProbeAsync(string botId)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        if (!await EnsureMaintainerAsync())
        {
            return;
        }

        if (!_registry.TryGetSnapshot(botId, out var snapshot))
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"未找到 Bot `{botId}`（可能已被移除）。", "### 未找到"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        track.Info("按钮触发只读诊断: ActorId={ActorId}, BotId={BotId}, Unit={Unit}",
            Context.User.Id, snapshot.BotId, snapshot.SystemdUnit ?? "(none)");

        var detail = await _systemdProbe.InspectDetailAsync(
            snapshot.SystemdUnit,
            snapshot.Pid,
            snapshot.BinName,
            CancellationToken.None);

        var card = DashboardMessageBuilder.BuildDiagnosticDetailCard(snapshot, detail);
        await FollowupAsync(
            components: card,
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [ComponentInteraction(DashboardCustomIds.JobsPrefix + "*", ignoreGroupNames: true)]
    public async Task JobHistoryAsync(string botId)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        if (!await EnsureMaintainerAsync())
        {
            return;
        }

        if (!_registry.TryGetSnapshot(botId, out var snapshot))
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"未找到 Bot `{botId}`（可能已被移除）。", "### 未找到"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        track.Info("按钮查看 Job 历史: ActorId={ActorId}, BotId={BotId}", Context.User.Id, snapshot.BotId);
        var card = DashboardMessageBuilder.BuildJobHistoryCard(snapshot);
        await FollowupAsync(
            components: card,
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [ComponentInteraction(DashboardCustomIds.RemovePrefix + "*", ignoreGroupNames: true)]
    public async Task RemoveCardAsync(string botId)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        if (!await EnsureMaintainerAsync())
        {
            return;
        }

        if (!_registry.TryGetSnapshot(botId, out var snapshot))
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"未找到 Bot `{botId}`（可能已被移除）。", "### 未找到"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        if (snapshot.Status is not (BotHealthStatus.Offline or BotHealthStatus.Stopped))
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail(
                    $"仅离线或已停服状态的卡片允许通过按钮移除，当前 `{snapshot.BotId}` 状态为 `{snapshot.Status}`。",
                    "### 无法移除"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        var removed = await _registry.RemoveBotAsync(snapshot.BotId);
        if (!removed)
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"移除 Bot `{snapshot.BotId}` 失败。", "### 操作失败"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        await _dashboard.RemoveBotCardsAsync(snapshot.CardMessages, CancellationToken.None);
        await _dashboard.RefreshAllAsync(CancellationToken.None);

        _auditLogger.Info(
            "按钮移除离线 Bot 卡片: ActorId={ActorId}, BotId={BotId}, PreviousStatus={Status}",
            Context.User.Id,
            snapshot.BotId,
            snapshot.Status);

        await FollowupAsync(
            components: MessagePrefab.OperateSuccess($"已移除 Bot `{snapshot.BotId}` 并清理对应卡片。"),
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
