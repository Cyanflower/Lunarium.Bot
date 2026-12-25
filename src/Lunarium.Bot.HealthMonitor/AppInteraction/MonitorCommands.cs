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
/// <c>/monitor</c> 运维斜杠命令（全部严格 <see cref="BaseRuleSet.RequireMaintainer"/> 且 <c>ephemeral</c> 回复）。
/// </summary>
[Group("monitor", "健康监控运维管理")]
public sealed class MonitorCommands : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ILogger _auditLogger;
    private readonly ConfigLoader<HealthMonitorConfig> _configLoader;
    private readonly BotRegistryService _registry;
    private readonly HealthEvaluator _evaluator;
    private readonly DashboardRenderer _dashboard;

    public MonitorCommands(
        ILogger logger,
        ConfigLoader<HealthMonitorConfig> configLoader,
        BotRegistryService registry,
        HealthEvaluator evaluator,
        DashboardRenderer dashboard)
    {
        _logger = logger.ForContext("AppInteraction.MonitorCommands");
        _auditLogger = logger.ForContext("Audit");
        _configLoader = configLoader;
        _registry = registry;
        _evaluator = evaluator;
        _dashboard = dashboard;
    }

    [SlashCommand("刷新", "立即执行一轮巡检并刷新宿主机面板与全部 Bot 卡片")]
    public async Task RefreshAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        if (!await EnsureMaintainerAsync())
        {
            return;
        }

        await _evaluator.EvaluateOnceAsync(CancellationToken.None);
        await _dashboard.RefreshAllAsync(CancellationToken.None);

        track.Info("手动刷新监控面板: ActorId={ActorId}", Context.User.Id);
        await FollowupAsync(
            components: MessagePrefab.OperateSuccess("已完成一轮状态巡检并刷新全部展示板消息。"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [SlashCommand("状态", "列出全部已登记 Bot 的当前运行状态")]
    public async Task StatusAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        if (!await EnsureMaintainerAsync())
        {
            return;
        }

        var bots = _registry.GetAllSnapshots();
        track.Info("查询监控总览: ActorId={ActorId}, BotCount={BotCount}", Context.User.Id, bots.Count);

        var card = DashboardMessageBuilder.BuildBotListCard(bots, DateTimeOffset.UtcNow);
        await FollowupAsync(
            components: card,
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [SlashCommand("移除", "从注册表移除已确认下线的 Bot 及其展示板卡片")]
    public async Task RemoveAsync(
        [Summary("bot_id", "要移除的 BotId")] string botId,
        [Summary("force", "是否强制移除非离线/已停服状态的 Bot（默认否）")] bool force = false)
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
                components: MessagePrefab.AnyFail($"未找到 Bot `{botId}`。", "### 未找到"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        if (!force && snapshot.Status is not (BotHealthStatus.Offline or BotHealthStatus.Stopped or BotHealthStatus.DuplicateConflict))
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail(
                    $"Bot `{snapshot.BotId}` 当前状态为 `{snapshot.Status}`，仅允许移除离线/已停服/冲突状态的记录（如确认需移除请指定 `force: true`）。",
                    "### 无法移除"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        var removed = await _registry.RemoveBotAsync(snapshot.BotId);
        if (!removed)
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"移除 Bot `{snapshot.BotId}` 失败（可能已被其他操作移除）。", "### 操作失败"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        await _dashboard.RemoveBotCardsAsync(snapshot.CardMessages, CancellationToken.None);
        await _dashboard.RefreshAllAsync(CancellationToken.None);

        _auditLogger.Info(
            "运维移除 Bot: ActorId={ActorId}, BotId={BotId}, PreviousStatus={Status}, Force={Force}",
            Context.User.Id,
            snapshot.BotId,
            snapshot.Status,
            force);

        await FollowupAsync(
            components: MessagePrefab.OperateSuccess($"已移除 Bot `{snapshot.BotId}` 并尝试清理其展示板卡片。"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [SlashCommand("静音", "设置或取消指定 Bot 的告警静音窗口（0 表示立即取消静音）")]
    public async Task MuteAsync(
        [Summary("bot_id", "目标 BotId")] string botId,
        [Summary("minutes", "静音分钟数（0=取消，最大 10080 即 7 天）"), MinValue(0), MaxValue(10080)] int minutes)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        if (!await EnsureMaintainerAsync())
        {
            return;
        }

        var duration = TimeSpan.FromMinutes(minutes);
        var updated = await _registry.SetMuteAsync(botId, duration);
        if (!updated)
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"未找到 Bot `{botId}`。", "### 未找到"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            return;
        }

        _auditLogger.Info(
            "运维设置告警静音: ActorId={ActorId}, BotId={BotId}, Minutes={Minutes}",
            Context.User.Id,
            botId.Trim(),
            minutes);

        var text = minutes == 0
            ? $"已取消 Bot `{botId.Trim()}` 的告警静音。"
            : $"已将 Bot `{botId.Trim()}` 静音 `{minutes}` 分钟（静音期间照常刷新状态与面板）。";

        await FollowupAsync(
            components: MessagePrefab.OperateSuccess(text),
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
