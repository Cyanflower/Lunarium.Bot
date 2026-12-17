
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
        var author = FormatUser(entry.AuthorId);
        var actor = FormatUser(entry.AddedBy, "系统/未知");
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
            - 操作人: {actor}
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
        var author = FormatUser(entry.AuthorId);
        var actor = FormatUser(actorId, "系统/未知");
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
            - 操作人: {actor}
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

    /// <summary>置顶告警按钮操作审计卡片（仅人工操作）。</summary>
    public static MessageComponent PinnedAlertDecisionAudit(
        ulong guildId,
        ulong channelId,
        PinnedAlertKind kind,
        ulong threadId,
        ulong previousThreadId,
        ulong actorId,
        PinnedDecision decision,
        string detail)
    {
        var actor = FormatUser(actorId, "系统/未知");
        var action = decision switch
        {
            PinnedDecision.Restored => kind == PinnedAlertKind.Updated ? "恢复旧置顶" : "恢复置顶",
            PinnedDecision.Discarded => kind == PinnedAlertKind.Updated ? "保持新置顶" : "忽略告警",
            PinnedDecision.TimedOut => "到期自动处理",
            _ => "处理告警"
        };
        var target = kind == PinnedAlertKind.Updated
            ? $"- 新置顶帖: <#{threadId}>\n- 旧置顶帖: <#{previousThreadId}>"
            : $"- 帖子: <#{threadId}>";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("置顶监控");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### 置顶告警操作
            - 操作人: {actor}
            - 父频道: <#{channelId}>
            - 告警类型: {KindText(kind)}
            {target}
            - 操作: {action}
            - 结果: {Flatten(detail, 200)}
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 服务器: {guildId}");
        }).Build();
    }

    /// <summary>归档配置创建/更新审计卡片（仅人工应用配置）。</summary>
    public static MessageComponent ArchiveConfigUpdated(
        ulong guildId,
        ulong actorId,
        bool created,
        IReadOnlyList<string> changes)
    {
        var actor = FormatUser(actorId, "系统/未知");
        var lines = new StringBuilder();
        foreach (var change in changes)
        {
            lines.AppendLine($"- {change}");
        }

        var body = lines.Length == 0 ? "- （无字段变更）" : lines.ToString().TrimEnd();

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("归档配置");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### {(created ? "已创建归档配置" : "已更新归档配置")}
            - 操作人: {actor}
            - 修改项:
            {body}
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 服务器: {guildId}");
        }).Build();
    }

    /// <summary>锁帖新增/更新审计卡片。</summary>
    public static MessageComponent ThreadLocked(ulong guildId, ThreadLockEntry entry, bool updated)
    {
        var author = FormatUser(entry.AuthorId);
        var actor = FormatUser(entry.LockedBy, "系统/未知");
        var reason = Flatten(entry.Reason, 200);
        var expire = entry.ExpireAt is { } expireAt
            ? $"<t:{expireAt.ToUnixTimeSeconds()}:F>"
            : "永久";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("锁帖");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### {(updated ? "已更新锁帖" : "已锁定帖子")}
            - 帖子: <#{entry.ThreadId}>
            - 作者: {author}
            - 操作人: {actor}
            - 原因: {reason}
            - 自动解锁: {expire}
            """);
            container.WithSeparator();
            container.WithTextDisplay(entry.ExpireAt is null
                ? $"-# 永久锁帖，不会自动解锁 | 服务器: {guildId}"
                : $"-# 到期后自动解锁并保持归档 | 服务器: {guildId}");
        }).Build();
    }

    /// <summary>手动解锁审计卡片（含帖子已删除时清理本地记录的提示）。</summary>
    public static MessageComponent ThreadUnlocked(
        ulong guildId,
        ulong threadId,
        ulong authorId,
        ulong actorId,
        bool wasLocked,
        bool keepArchived,
        string? previousReason,
        bool threadNotFound = false)
    {
        var author = FormatUser(authorId);
        var actor = FormatUser(actorId, "系统/未知");
        var reason = Flatten(previousReason ?? string.Empty, 200);
        var status = threadNotFound
            ? "帖子不存在或已删除，已清理本地锁帖记录"
            : wasLocked
                ? "已解除锁定"
                : "该帖原本未处于锁定状态";
        var archive = wasLocked
            ? (keepArchived ? "保持归档" : "不保持归档")
            : "未改动";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("锁帖");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### 已处理解锁
            - 帖子: <#{threadId}>
            - 作者: {author}
            - 操作人: {actor}
            - 结果: {status}
            - 归档: {archive}
            - 原锁帖原因: {reason}
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 服务器: {guildId}");
        }).Build();
    }

    /// <summary>到期自动解锁成功卡片。</summary>
    public static MessageComponent ThreadAutoUnlocked(ulong guildId, ThreadLockEntry entry, bool wasLocked)
    {
        var author = FormatUser(entry.AuthorId);
        var actor = FormatUser(entry.LockedBy, "系统/未知");
        var reason = Flatten(entry.Reason, 200);
        var result = wasLocked
            ? "已解除锁定并保持归档"
            : "帖子已不再处于锁定状态，仅清理本地记录";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("锁帖");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### 到期自动解锁
            - 帖子: <#{entry.ThreadId}>
            - 作者: {author}
            - 原锁定人: {actor}
            - 原因: {reason}
            - 结果: {result}
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 服务器: {guildId}");
        }).Build();
    }

    /// <summary>到期自动解锁连续失败、停止重试的告警卡片。</summary>
    public static MessageComponent ThreadAutoUnlockFailed(
        ulong guildId,
        ThreadLockEntry entry,
        int attempts,
        string errorDetail)
    {
        var author = FormatUser(entry.AuthorId);
        var actor = FormatUser(entry.LockedBy, "系统/未知");
        var reason = Flatten(entry.Reason, 200);
        var detail = Flatten(errorDetail, 200);

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithTextDisplay("锁帖");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### ⚠️ 到期自动解锁失败
            - 帖子: <#{entry.ThreadId}>
            - 作者: {author}
            - 原锁定人: {actor}
            - 原因: {reason}
            - 连续失败: {attempts} 次（已停止重试）
            - 错误: {detail}
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 请手动检查该帖并解除锁定 | 服务器: {guildId}");
        }).Build();
    }

    /// <summary>
    /// 锁帖列表（只读，含尚未完成自动解锁的到期记录）。
    /// 单条 TextDisplay 最多 20 条，且总字符不超过 3600。
    /// </summary>
    public static MessageComponent ThreadLockList(
        string guildName,
        IReadOnlyList<ThreadLockEntry> entries,
        DateTimeOffset now,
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
            var reason = Flatten(entry.Reason, 60);
            var expire = entry.ExpireAt is not { } expireAt
                ? "永久"
                : expireAt <= now
                    ? "待自动解锁"
                    : $"<t:{expireAt.ToUnixTimeSeconds()}:R>";
            var line = $"- <#{entry.ThreadId}> | 作者 {author} | 解锁 {expire} | {reason}\n";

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
            container.WithTextDisplay("锁帖");
            container.WithSeparator();
            container.WithTextDisplay($"### {guildName} {scope}锁帖 {entries.Count} 条");
            container.WithSeparator();
            container.WithTextDisplay(entries.Count == 0 ? "当前没有有效的锁帖记录" : body);
        }).Build();
    }

    private static string FormatUser(ulong userId, string fallback = "未知")
        => userId == 0 ? fallback : $"<@{userId}>";

    private static string Flatten(string reason, int maxLength)
    {
        var flattened = (reason ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return flattened.Length == 0 ? "（未填写）" : flattened.Slice(maxLength);
    }

    private static string KindText(PinnedAlertKind kind)
        => kind == PinnedAlertKind.Updated ? "换置顶" : "掉置顶";
}