using System.Text;

using Discord;

using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.Framework.Notifications;

/// <summary>
/// 通用运维告警卡片数据（供 <c>HealthMonitor</c> 与各 Bot 本地回退/直连通知共用）。
/// </summary>
public sealed record OpsAlertCard(
    IncidentSeverity Severity,
    bool IsRecovery,
    string Title,
    string BotId,
    int? Pid = null,
    string? SystemdUnit = null,
    string? SourceTag = null,
    string? Category = null,
    string? Detail = null,
    DateTimeOffset? OccurredAt = null,
    TimeSpan? DowntimeDuration = null,
    int SuppressedCount = 0);

/// <summary>
/// 统一的运维告警 <see cref="ComponentBuilderV2"/> 卡片构建器。
/// </summary>
public static class OpsAlertCardBuilder
{
    public const int MaxTitleLength = 200;
    public const int MaxDetailLength = 1800;

    /// <summary>将时间格式化为 Discord 相对时间与精确到秒的本地日期时间（<c>&lt;t:unix:R&gt; | &lt;t:unix:d&gt; &lt;t:unix:T&gt;</c>）。</summary>
    public static string FormatDiscordTimestamp(DateTimeOffset timestamp)
    {
        var unix = timestamp.ToUnixTimeSeconds();
        return $"<t:{unix}:R> | <t:{unix}:d> <t:{unix}:T>";
    }

    /// <summary>构建统一风格的 <c>P0</c>–<c>P3</c> 或 <c>[恢复]</c> 告警卡片。</summary>
    public static MessageComponent Build(OpsAlertCard card, ulong? mentionUserId = null)
        => Build(
            card,
            mentionUserIds: mentionUserId is > 0 ? [mentionUserId.Value] : null,
            mentionRoleIds: null);

    /// <summary>构建统一风格的 <c>P0</c>–<c>P3</c> 或 <c>[恢复]</c> 告警卡片（支持多个用户与身份组提及，自动去重并忽略 0）。</summary>
    public static MessageComponent Build(
        OpsAlertCard card,
        IReadOnlyCollection<ulong>? mentionUserIds,
        IReadOnlyCollection<ulong>? mentionRoleIds = null)
    {
        ArgumentNullException.ThrowIfNull(card);

        var (color, headingPrefix) = card.IsRecovery
            ? (Color.DarkGreen, "✅ [恢复]")
            : card.Severity switch
            {
                IncidentSeverity.Critical => (Color.Red, $"🚨 [P{(int)card.Severity}]"),
                IncidentSeverity.Error => (Color.Orange, $"❌ [P{(int)card.Severity}]"),
                IncidentSeverity.Warning => (Color.Gold, $"⚠️ [P{(int)card.Severity}]"),
                _ => (Color.Blue, $"ℹ️ [P{(int)card.Severity}]"),
            };

        var truncatedTitle = HealthProtoLimits.Truncate(card.Title, MaxTitleLength) ?? string.Empty;
        var heading = string.IsNullOrWhiteSpace(card.SourceTag)
            ? $"### {headingPrefix} {truncatedTitle}"
            : $"### {headingPrefix}[{card.SourceTag.Trim()}] {truncatedTitle}";

        var bodySb = new StringBuilder();
        var trimmedBotId = card.BotId?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedBotId)
            && !truncatedTitle.Contains(trimmedBotId, StringComparison.OrdinalIgnoreCase))
        {
            bodySb.AppendLine($"**Bot**: `{trimmedBotId}`");
        }

        if (card.Pid is > 0 || card.SystemdUnit is not null)
        {
            var unit = string.IsNullOrWhiteSpace(card.SystemdUnit) ? "非 systemd" : card.SystemdUnit.Trim();
            bodySb.AppendLine($"**Unit**: `{unit}`");
        }

        if (card.Pid is > 0)
        {
            bodySb.AppendLine($"**PID**: `{card.Pid.Value}`");
        }

        if (!string.IsNullOrWhiteSpace(card.Category))
        {
            bodySb.AppendLine($"**分类**: `{card.Category.Trim()}`");
        }

        if (card.DowntimeDuration is { } downtime)
        {
            bodySb.AppendLine($"**持续时长**: `{FormatDuration(downtime)}`");
        }

        if (card.SuppressedCount > 0)
        {
            bodySb.AppendLine($"**冷却期合并次数**: `{card.SuppressedCount}`");
        }

        if (!string.IsNullOrWhiteSpace(card.Detail))
        {
            var trimmedDetail = HealthProtoLimits.Truncate(card.Detail.Trim(), MaxDetailLength)!;
            if (bodySb.Length > 0 && !trimmedDetail.StartsWith("**", StringComparison.Ordinal))
            {
                bodySb.AppendLine();
            }

            bodySb.Append(trimmedDetail);
        }

        var bodyText = bodySb.ToString().TrimEnd();
        var occurredAt = card.OccurredAt ?? DateTimeOffset.UtcNow;

        var mentions = new List<string>();
        if (!card.IsRecovery && card.Severity == IncidentSeverity.Critical)
        {
            var seenRoles = new HashSet<ulong>();
            if (mentionRoleIds is not null)
            {
                foreach (var roleId in mentionRoleIds)
                {
                    if (roleId != 0 && seenRoles.Add(roleId))
                    {
                        mentions.Add($"<@&{roleId}>");
                    }
                }
            }

            var seenUsers = new HashSet<ulong>();
            if (mentionUserIds is not null)
            {
                foreach (var userId in mentionUserIds)
                {
                    if (userId != 0 && seenUsers.Add(userId))
                    {
                        mentions.Add($"<@{userId}>");
                    }
                }
            }
        }

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(color);
                container.WithTextDisplay(heading);
                if (bodyText.Length > 0)
                {
                    container.WithSeparator();
                    container.WithTextDisplay(bodyText);
                }

                container.WithSeparator();
                if (mentions.Count > 0)
                {
                    container.WithTextDisplay($"通知维护者: {string.Join(' ', mentions)}");
                }

                container.WithTextDisplay($"-# 时间: {FormatDiscordTimestamp(occurredAt)}");
            })
            .Build();
    }

    /// <summary>将时长格式化为简洁易读文本（如 <c>2d 3h 15m</c> / <c>3m 12s</c> / <c>45s</c>）。</summary>
    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is not { } span || span < TimeSpan.Zero)
        {
            return "N/A";
        }

        if (span.TotalDays >= 1)
        {
            return $"{(int)span.TotalDays}d {span.Hours}h {span.Minutes}m";
        }

        if (span.TotalHours >= 1)
        {
            return $"{span.Hours}h {span.Minutes}m";
        }

        if (span.TotalMinutes >= 1)
        {
            return $"{span.Minutes}m {span.Seconds}s";
        }

        return $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))}s";
    }
}
