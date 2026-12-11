
using System.Text;
using Discord;
using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Framework;

namespace Lunarium.Bot.Archive.Notifier;

public static class NotifierComponent
{
    public static MessageComponent PinnedScanFailed(string? reason = null, Exception? ex = null)
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("论坛置顶帖监控失败");
            container.WithSeparator();
            if (reason is not null)
            {
                container.WithTextDisplay(reason);
                container.WithSeparator();
            }
            if (ex is not null)
            {
                container.WithTextDisplay(ex.Message);
                container.WithSeparator();
            }
        }).Build();
    }

    public static MessageComponent PinnedAdded(IReadOnlyList<PinnedChange> changes, string? reason = null)
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("论坛置顶帖监控");
            container.WithSeparator();
            var sb = new StringBuilder();
            int i = 0;
            foreach (var change in changes)
            {
                sb.AppendLine($"- <#{change.ChannelId}> : <#{change.ThreadId}>");
                i++;
                if (i >= 30)
                {
                    sb.AppendLine($"其余 {changes.Count - 30} 个已省略....");
                    break;
                }
            }
            container.WithSeparator();
            if (reason is not null)
            {
                container.WithTextDisplay(reason);
                container.WithSeparator();
            }
            container.WithTextDisplay($"""
            新增置顶帖 {changes.Count} 个
            {sb.ToString()}
            """);
        }).Build();
    }

    /// <summary>告警卡片按钮的 customId：pinned:{restore|discard}:{guildId}:{channelId}。</summary>
    public static string DecisionCustomId(string decision, ulong guildId, ulong channelId)
        => $"pinned:{decision}:{guildId}:{channelId}";

    /// <summary>掉置顶告警：父频道里一个置顶帖都没有了。</summary>
    public static MessageComponent PinnedLost(ulong guildId, ulong channelId, ulong threadId, DateTimeOffset expirationDate)
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("论坛置顶帖监控");
            container.WithSeparator();
            container.WithTextDisplay($"论坛 <#{channelId}> 置顶帖 <#{threadId}> 丢失置顶状态");
            container.WithSeparator();
            container.WithTextDisplay($"-# 到期将自动选择**恢复置顶帖** | 到期时间: <t:{expirationDate.ToUnixTimeSeconds()}:R>");
            container.WithActionRow(row =>
            {
                row.WithButton(
                    label: "恢复置顶",
                    customId: DecisionCustomId("restore", guildId, channelId),
                    style: ButtonStyle.Success,
                    emote: new Emoji("📌"));
                row.WithButton(
                    label: "忽略",
                    customId: DecisionCustomId("discard", guildId, channelId),
                    style: ButtonStyle.Secondary,
                    emote: new Emoji("🗑️"));
            });
        }).Build();
    }

    /// <summary>换置顶告警：同一父频道的置顶帖被替换。</summary>
    public static MessageComponent PinnedUpdated(ulong guildId, ulong channelId, ulong before, ulong after, DateTimeOffset expirationDate)
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("论坛置顶帖监控");
            container.WithSeparator();
            container.WithTextDisplay($"""
            论坛 <#{channelId}> 置顶帖发生变更
            - 新置顶帖: <#{after}>
            - 旧置顶帖: <#{before}>
            旧置顶帖已被新置顶帖替换
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 到期将自动选择**保持新置顶帖** | 到期时间: <t:{expirationDate.ToUnixTimeSeconds()}:R>");
            container.WithActionRow(row =>
            {
                row.WithButton(
                    label: "恢复旧置顶",
                    customId: DecisionCustomId("restore", guildId, channelId),
                    style: ButtonStyle.Success,
                    emote: new Emoji("↩️"));
                row.WithButton(
                    label: "保持新置顶",
                    customId: DecisionCustomId("discard", guildId, channelId),
                    style: ButtonStyle.Secondary,
                    emote: new Emoji("✅"));
            });
        }).Build();
    }

    /// <summary>告警收尾卡片（无按钮）。</summary>
    public static MessageComponent PinnedAlertClosed(PinnedAlert alert, string detail)
    {
        var previous = alert.PreviousThreadId == 0 ? string.Empty : $"\n- 旧置顶帖: <#{alert.PreviousThreadId}>";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("论坛置顶帖监控");
            container.WithSeparator();
            container.WithTextDisplay($"""
            - 父频道: <#{alert.ChannelId}>
            - 新置顶帖: <#{alert.ThreadId}>{previous}
            """);
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### {DecisionTitle(alert.Decision)}
            {detail}
            """);
        }).Build();
    }

    private static string DecisionTitle(PinnedDecision decision) => decision switch
    {
        PinnedDecision.Restored => "已恢复置顶",
        PinnedDecision.Discarded => "已忽略该提醒",
        PinnedDecision.TimedOut => "到期自动处理",
        _ => "处理完成"
    };

    /// <summary>置顶告警状态列表（只读，最多展示 20 条）。</summary>
    public static MessageComponent PinnedStatusList(string guildName, IReadOnlyList<PinnedAlert> alerts)
    {
        var sb = new StringBuilder();
        var shown = 0;

        foreach (var alert in alerts)
        {
            sb.AppendLine($"- <#{alert.ChannelId}> → <#{alert.ThreadId}> | {KindText(alert.Kind)} | 到期 <t:{alert.ExpireAt.ToUnixTimeSeconds()}:R>");

            if (++shown >= 20)
            {
                if (alerts.Count > shown)
                {
                    sb.AppendLine($"-# 其余 {alerts.Count - shown} 条已省略");
                }

                break;
            }
        }

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("论坛置顶帖监控");
            container.WithSeparator();
            container.WithTextDisplay($"### {guildName} 待处理告警 {alerts.Count} 条");
            container.WithSeparator();
            container.WithTextDisplay(alerts.Count == 0 ? "当前没有待处理的置顶告警" : sb.ToString());
        }).Build();
    }

    /// <summary>优先归档新增/更新审计卡片。</summary>
    public static MessageComponent PriorityArchiveAdded(ulong guildId, PriorityArchiveEntry entry, bool updated)
    {
        var author = entry.AuthorId == 0 ? "未知" : $"<@{entry.AuthorId}>";
        var reason = Flatten(entry.Reason, 200);
        var expire = entry.ExpireAt is { } expireAt
            ? $"<t:{expireAt.ToUnixTimeSeconds()}:R>"
            : "永久";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("优先归档");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### {(updated ? "已更新优先归档" : "已新增优先归档")}
            - 帖子: <#{entry.ThreadId}>
            - 作者: {author}
            - 操作人: <@{entry.AddedBy}>
            - 原因: {reason}
            - 到期: {expire}
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 下次归档时会无条件归档该帖 | 服务器: {guildId}");
        }).Build();
    }

    /// <summary>优先归档移除审计卡片（仅移除记录，不解除归档状态）。</summary>
    public static MessageComponent PriorityArchiveRemoved(ulong guildId, PriorityArchiveEntry entry, ulong actorId)
    {
        var author = entry.AuthorId == 0 ? "未知" : $"<@{entry.AuthorId}>";
        var expire = entry.ExpireAt is { } expireAt
            ? $"<t:{expireAt.ToUnixTimeSeconds()}:R>"
            : "永久";
        var reason = Flatten(entry.Reason, 200);

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("优先归档");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### 已移除优先归档
            - 帖子: <#{entry.ThreadId}>
            - 作者: {author}
            - 操作人: <@{actorId}>
            - 原因: {reason}
            - 原到期: {expire}
            - 说明: 仅移除优先归档记录，不解除帖子当前的归档状态
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 服务器: {guildId}");
        }).Build();
    }

    /// <summary>
    /// 优先归档列表（只读）。单条 TextDisplay 最多 20 条，且总字符不超过 3600。
    /// </summary>
    public static MessageComponent PriorityArchiveList(
        string guildName,
        IReadOnlyList<PriorityArchiveEntry> entries,
        ulong? authorId = null)
    {
        const int maxItems = 20;
        const int maxChars = 3600;
        const int reservedForOmitted = 48;

        var sb = new StringBuilder();
        var shown = 0;

        foreach (var entry in entries)
        {
            if (shown >= maxItems)
            {
                break;
            }

            var author = entry.AuthorId == 0 ? "未知" : $"<@{entry.AuthorId}>";
            var expire = entry.ExpireAt is { } expireAt
                ? $"<t:{expireAt.ToUnixTimeSeconds()}:R>"
                : "永久";
            var reason = Flatten(entry.Reason, 60);
            var line = $"- <#{entry.ThreadId}> | 作者 {author} | 到期 {expire} | {reason}\n";

            if (sb.Length + line.Length > maxChars - reservedForOmitted)
            {
                break;
            }

            sb.Append(line);
            shown++;
        }

        if (entries.Count > shown)
        {
            sb.AppendLine($"-# 其余 {entries.Count - shown} 条已省略");
        }

        var body = sb.ToString();
        if (body.Length > maxChars)
        {
            body = body[..maxChars];
        }

        var scope = authorId is { } id ? $"作者 <@{id}> 的" : string.Empty;

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("优先归档");
            container.WithSeparator();
            container.WithTextDisplay($"### {guildName} {scope}优先归档 {entries.Count} 条");
            container.WithSeparator();
            container.WithTextDisplay(entries.Count == 0 ? "当前没有有效的优先归档" : body);
        }).Build();
    }

    private static string Flatten(string reason, int maxLength)
    {
        var flattened = (reason ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return flattened.Length == 0 ? "（未填写）" : flattened.Slice(maxLength);
    }

    private static string KindText(PinnedAlertKind kind)
        => kind == PinnedAlertKind.Updated ? "换置顶" : "掉置顶";
}