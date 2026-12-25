using Discord;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.HealthMonitor.Alerting;

/// <summary>
/// 独立告警频道推送器：
/// 仅投递至各服务器的 <see cref="GuildConfig.AlertChannelId"/>（绝不写入展示板频道），
/// 高优非恢复告警按配置精确 <c>@</c> <c>PrimaryMaintainerId</c>、<see cref="GuildConfig.MaintainerIds"/>、<see cref="GuildConfig.MaintainerRoleIds"/> 并可选私信主维护者。
/// 底层投递与卡片排版复用 Framework 的 <see cref="IDiscordNotificationSender"/> 与 <see cref="OpsAlertCardBuilder"/>。
/// </summary>
public sealed class AlertNotifier : IAlertSink
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<HealthMonitorConfig> _configLoader;
    private readonly IDiscordNotificationSender _sender;

    internal AlertNotifier(
        ILogger logger,
        ConfigLoader<HealthMonitorConfig> configLoader,
        IDiscordNotificationSender sender)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(configLoader);
        ArgumentNullException.ThrowIfNull(sender);

        _logger = logger.ForContext("AlertNotifier");
        _configLoader = configLoader;
        _sender = sender;
    }

    public static MessageComponent BuildAlertComponent(MonitorAlertEvent alert, ulong? mentionUserId)
        => BuildAlertComponent(
            alert,
            mentionUserIds: mentionUserId is > 0 ? [mentionUserId.Value] : null,
            mentionRoleIds: null);

    public static MessageComponent BuildAlertComponent(
        MonitorAlertEvent alert,
        IReadOnlyCollection<ulong>? mentionUserIds,
        IReadOnlyCollection<ulong>? mentionRoleIds = null)
    {
        ArgumentNullException.ThrowIfNull(alert);

        return OpsAlertCardBuilder.Build(
            new OpsAlertCard(
                Severity: alert.Severity,
                IsRecovery: alert.IsRecovery,
                Title: alert.Title,
                BotId: alert.BotId,
                Pid: alert.Pid,
                SystemdUnit: alert.SystemdUnit,
                SourceTag: null,
                Category: null,
                Detail: alert.Detail,
                OccurredAt: alert.OccurredAt,
                DowntimeDuration: alert.DowntimeDuration,
                SuppressedCount: alert.SuppressedCount),
            mentionUserIds,
            mentionRoleIds);
    }

    public async Task PublishAsync(MonitorAlertEvent alert, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(alert);

        LogAlert(alert);

        var config = _configLoader.Value;
        var primaryMaintainerId = config.DeployerConfig.PrimaryMaintainerId;
        var isHighPriority = !alert.IsRecovery && alert.Severity == IncidentSeverity.Critical;
        var sendDm = false;

        foreach (var (guildId, guildConfig) in config.GuildConfigs)
        {
            if (isHighPriority && guildConfig.DirectMessageMaintainerOnCritical)
            {
                sendDm = true;
            }

            if (guildConfig.AlertChannelId == 0)
            {
                continue;
            }

            List<ulong> mentionUserIds = [];
            List<ulong> mentionRoleIds = [];
            if (isHighPriority && guildConfig.MentionMaintainerOnCritical)
            {
                mentionUserIds = CollectUniqueNonZeroIds(primaryMaintainerId, guildConfig.MaintainerIds);
                mentionRoleIds = CollectUniqueNonZeroIds(primaryId: 0, guildConfig.MaintainerRoleIds);
            }

            var allowedMentions = mentionUserIds.Count > 0 || mentionRoleIds.Count > 0
                ? new AllowedMentions
                {
                    UserIds = mentionUserIds,
                    RoleIds = mentionRoleIds,
                }
                : AllowedMentions.None;

            var component = BuildAlertComponent(alert, mentionUserIds, mentionRoleIds);

            try
            {
                await _sender.SendChannelComponentAsync(
                    guildConfig.AlertChannelId,
                    component,
                    allowedMentions,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.Error(
                    ex,
                    "推送告警至频道失败: GuildId={GuildId}, ChannelId={ChannelId}, BotId={BotId}, Kind={Kind}",
                    guildId,
                    guildConfig.AlertChannelId,
                    alert.BotId,
                    alert.Kind);
            }
        }

        if (sendDm && primaryMaintainerId != 0)
        {
            var dmComponent = BuildAlertComponent(alert, mentionUserId: null);
            await _sender.TrySendDirectMessageAsync(
                primaryMaintainerId,
                dmComponent,
                AllowedMentions.None,
                cancellationToken);
        }
    }

    private static List<ulong> CollectUniqueNonZeroIds(ulong primaryId, IEnumerable<ulong>? extraIds)
    {
        var result = new List<ulong>();
        var seen = new HashSet<ulong>();

        if (primaryId != 0 && seen.Add(primaryId))
        {
            result.Add(primaryId);
        }

        if (extraIds is not null)
        {
            foreach (var id in extraIds)
            {
                if (id != 0 && seen.Add(id))
                {
                    result.Add(id);
                }
            }
        }

        return result;
    }

    private void LogAlert(MonitorAlertEvent alert)
    {
        if (alert.IsRecovery)
        {
            _logger.Info(
                "[恢复][P{Priority}] {BotId} {Kind}: {Title}",
                (int)alert.Severity,
                alert.BotId,
                alert.Kind,
                alert.Title);
            return;
        }

        switch (alert.Severity)
        {
            case IncidentSeverity.Critical:
                _logger.Critical("[告警][P0] {BotId} {Kind}: {Title}", alert.BotId, alert.Kind, alert.Title);
                break;
            case IncidentSeverity.Error:
                _logger.Error("[告警][P1] {BotId} {Kind}: {Title}", alert.BotId, alert.Kind, alert.Title);
                break;
            case IncidentSeverity.Warning:
                _logger.Warning("[告警][P2] {BotId} {Kind}: {Title}", alert.BotId, alert.Kind, alert.Title);
                break;
            default:
                _logger.Info("[提示][P3] {BotId} {Kind}: {Title}", alert.BotId, alert.Kind, alert.Title);
                break;
        }
    }
}
