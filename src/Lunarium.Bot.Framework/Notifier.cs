using System.Text;

using Discord;
using Discord.WebSocket;

using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Framework;

public sealed class Notifier
{
    private const int MaxSectionLength = 1800;

    private readonly ILogger _logger;
    private readonly DiscordSocketClient _client;
    private readonly IDiscordNotificationSender _sender;

    public Notifier(ILogger logger, DiscordSocketClient client)
        : this(logger, client, new DiscordNotificationSender(logger, client))
    {
    }

    [ActivatorUtilitiesConstructor]
    public Notifier(ILogger logger, DiscordSocketClient client, IDiscordNotificationSender sender)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(sender);

        _logger = logger.ForContext("Notifier");
        _client = client;
        _sender = sender;
    }

    public async Task ReConnect(ulong maintainerId, HealthMonitor? healthMonitor = null)
    {
        try
        {
            var latencyLogs = healthMonitor?.GetLatencyLogs(5) ?? ["HealthMonitor Not Running"];
            var connectStateLogs = healthMonitor?.GetConnectStateLogs(5) ?? ["HealthMonitor Not Running"];

            var botName = _client.CurrentUser?.Username ?? "UnknownBot";
            var botId = _client.CurrentUser?.Id ?? 0;

            _logger.Warning("BOT 客户端重新连接, 登录 BOT : {ClientCurrentUserUsername}({ClientCurrentUserId})", botName, botId);
            _logger.Warning("检测到 BOT 客户端在运行时重新连接 Discord API 网关事件");

            if (healthMonitor is not null)
            {
                foreach (var log in latencyLogs)
                {
                    _logger.Warning(log);
                }

                foreach (var log in connectStateLogs)
                {
                    _logger.Warning(log);
                }
            }

            if (maintainerId == 0)
            {
                _logger.Info("未配置主维护者用户ID（0），跳过发送重连通知私信");
                return;
            }

            var component = BuildReconnectComponent(
                botName,
                botId,
                healthMonitor is not null ? latencyLogs : null,
                healthMonitor is not null ? connectStateLogs : null,
                DateTimeOffset.UtcNow);

            var sent = await _sender.TrySendDirectMessageAsync(maintainerId, component, AllowedMentions.None);
            if (sent)
            {
                _logger.Info("已向维护者({MaintainerId})发送重连通知私信", maintainerId);
            }
            else
            {
                _logger.Warning("向维护者({MaintainerId})发送重连通知私信未成功", maintainerId);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "ReConnect 处理失败");
        }
    }

    public async Task SendLoginNotificationAsync(ulong statusChannelId, List<ulong>? DeployGuildList = null, string? appendDescription = null)
    {
        if (statusChannelId == 0)
        {
            _logger.Info("未配置运维状态频道（0），跳过发送登录消息通知");
            return;
        }

        var botName = _client.CurrentUser?.Username ?? "UnknownBot";
        var botId = _client.CurrentUser?.Id ?? 0;
        var validGuilds = new List<(string Name, ulong Id)>();
        var invalidGuildIds = new List<ulong>();

        if (DeployGuildList is not null)
        {
            foreach (var id in DeployGuildList)
            {
                var guild = _client.GetGuild(id);
                if (guild is not null)
                {
                    validGuilds.Add((guild.Name, id));
                }
                else
                {
                    _logger.Warning("警告: 机器人不在配置的服务器 {GuildId} 中，已跳过。", id);
                    invalidGuildIds.Add(id);
                }
            }
        }

        var component = BuildLoginNotificationComponent(
            botName,
            botId,
            DeployGuildList is not null ? validGuilds : null,
            invalidGuildIds,
            appendDescription,
            DateTimeOffset.UtcNow);

        var sent = await _sender.SendChannelComponentAsync(statusChannelId, component, AllowedMentions.None);
        if (sent is not null)
        {
            _logger.Info("成功发送登录消息通知: ChannelId={ChannelId}, MessageId={MessageId}", statusChannelId, sent.Id);
        }
        else
        {
            _logger.Warning("发送登录消息通知未成功: ChannelId={ChannelId}", statusChannelId);
        }
    }

    public async Task SendKeyEntryMessageAsync(ulong statusChannelId, CustomId customId, string? content = null)
    {
        if (statusChannelId == 0)
        {
            _logger.Info("未配置运维状态频道（0），跳过发送密钥输入提示");
            return;
        }

        var message = await _sender.SendChannelComponentAsync(
            statusChannelId,
            MessagePrefab.EntryKey(customId, content),
            AllowedMentions.None);

        if (message is not null)
        {
            _logger.Info("已发送密钥输入提示: ChannelId={ChannelId}, MessageId={MessageId}, CustomId={CustomId}",
                statusChannelId, message.Id, customId);
        }
        else
        {
            _logger.Warning("无法发送密钥输入提示: ChannelId={ChannelId}", statusChannelId);
        }
    }

    internal static MessageComponent BuildReconnectComponent(
        string? botName,
        ulong botId,
        IReadOnlyList<string>? latencyLogs,
        IReadOnlyList<string>? connectStateLogs,
        DateTimeOffset occurredAt)
    {
        var displayName = string.IsNullOrWhiteSpace(botName) ? "UnknownBot" : botName;
        var sb = new StringBuilder();
        sb.AppendLine($"**登录 Bot**: {displayName} (`{botId}`)");
        sb.AppendLine($"**时间**: <t:{occurredAt.ToUnixTimeSeconds()}:R>");
        sb.AppendLine("检测到 Bot 客户端在运行时重新连接 Discord API 网关。");

        if (latencyLogs is { Count: > 0 } || connectStateLogs is { Count: > 0 })
        {
            var logSb = new StringBuilder();
            if (latencyLogs is { Count: > 0 })
            {
                foreach (var log in latencyLogs)
                {
                    logSb.AppendLine(log);
                }
            }

            if (connectStateLogs is { Count: > 0 })
            {
                foreach (var log in connectStateLogs)
                {
                    logSb.AppendLine(log);
                }
            }

            var logText = HealthProtoLimits.Truncate(logSb.ToString().TrimEnd(), MaxSectionLength);
            if (!string.IsNullOrWhiteSpace(logText))
            {
                sb.AppendLine();
                sb.AppendLine("```text");
                sb.AppendLine(logText);
                sb.Append("```");
            }
        }

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(Color.Gold);
                container.WithTextDisplay("### 🔄 Bot 客户端重新连接");
                container.WithSeparator();
                container.WithTextDisplay(HealthProtoLimits.Truncate(sb.ToString().TrimEnd(), 3500) ?? string.Empty);
            })
            .Build();
    }

    internal static MessageComponent BuildLoginNotificationComponent(
        string? botName,
        ulong botId,
        IReadOnlyList<(string Name, ulong Id)>? validGuilds,
        IReadOnlyList<ulong>? invalidGuildIds,
        string? appendDescription,
        DateTimeOffset occurredAt)
    {
        var displayName = string.IsNullOrWhiteSpace(botName) ? "UnknownBot" : botName;
        var sb = new StringBuilder();
        sb.AppendLine($"**登录 Bot**: {displayName} (`{botId}`)");
        sb.AppendLine($"**时间**: <t:{occurredAt.ToUnixTimeSeconds()}:R>");

        if (validGuilds is not null)
        {
            sb.AppendLine();
            sb.AppendLine("**部署服务器**:");
            if (validGuilds.Count == 0)
            {
                sb.AppendLine("> - （无有效部署服务器）");
            }
            else
            {
                foreach (var (name, id) in validGuilds)
                {
                    sb.AppendLine($"> - {name}");
                    sb.AppendLine($"> -# ID: `{id}`");
                }
            }
        }

        if (invalidGuildIds is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("**⚠️ 无效配置（当前 Bot 不在以下服务器中）**:");
            foreach (var invalidId in invalidGuildIds)
            {
                sb.AppendLine($"> - ID: `{invalidId}`");
            }
        }

        if (!string.IsNullOrWhiteSpace(appendDescription))
        {
            sb.AppendLine();
            sb.Append(HealthProtoLimits.Truncate(appendDescription.TrimEnd(), MaxSectionLength));
        }

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(Color.DarkGreen);
                container.WithTextDisplay("### 🚀 Bot 上线通知");
                container.WithSeparator();
                container.WithTextDisplay(HealthProtoLimits.Truncate(sb.ToString().TrimEnd(), 3500) ?? string.Empty);
            })
            .Build();
    }
}
