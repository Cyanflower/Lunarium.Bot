using System.Globalization;
using System.Text;
using Discord;
using Lunarium.Bot.HealthMonitor.HostMetrics;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Dashboard;

/// <summary>展示板交互按钮的 <c>CustomId</c> 约定。</summary>
public static class DashboardCustomIds
{
    public const string RefreshAll = "hm:refresh";
}

/// <summary>
/// 展示板与运维总览卡片纯渲染工厂（零网络依赖）。
/// <para>
/// 说明：宿主机系统面板是仓库内对 <c>project_style.md §6.1</c> 的唯一有意识例外，
/// 使用 <see cref="EmbedBuilder"/> 以利用 inline 多列网格；其余 Bot 汇总页与回复一律使用 <see cref="ComponentBuilderV2"/>。
/// </para>
/// </summary>
public static class DashboardMessageBuilder
{
    public const int MaxBotsPerMessage = 6;

    private const int MaxPageTextChars = 3800;
    private const int MaxJobsOnCard = 8;
    private const int CompactJobsOnCard = 3;
    private const int MaxJobInfoChars = 60;
    private const int CompactJobInfoChars = 30;
    private const int MaxIncidentsOnCard = 5;
    private const int MaxSectionTextChars = 3200;

    public static (Embed Embed, MessageComponent RefreshComponent) BuildSystemDashboard(
        HostMetricsSnapshot metrics,
        IReadOnlyList<BotRuntimeSnapshot> bots,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(bots);

        var online = bots.Count(b => b.Status == BotHealthStatus.Online);
        var degraded = bots.Count(b => b.Status is BotHealthStatus.Degraded or BotHealthStatus.Restarting);
        var abnormal = bots.Count(b => b.Status is BotHealthStatus.Offline or BotHealthStatus.DuplicateConflict);
        var stopped = bots.Count(b => b.Status == BotHealthStatus.Stopped);

        var color = abnormal > 0
            ? Color.Red
            : degraded > 0
                ? Color.Gold
                : online > 0
                    ? Color.DarkGreen
                    : Color.Blue;

        var nowUnix = now.ToUnixTimeSeconds();
        var info = metrics.StaticInfo;
        var mountPath = NonEmptyOrFallback(Truncate(info.DiskMountPath, 48), "/");
        var summaryLine = $"🟢 **{online}** 在线 · 🟡 **{degraded}** 降级/重启 · 🔴 **{abnormal}** 异常 · ⚪ **{stopped}** 停服";
        var diskLine = SparklineFormatter.FormatDiskProgressLine(metrics);
        var description =
            $"**🖥️ 系统信息**\n" +
            $"报告于: <t:{nowUnix}:f> | <t:{nowUnix}:R>\n" +
            $"挂载点: {mountPath} · 共监控 {bots.Count} 个服务\n" +
            $"{summaryLine}\n" +
            $"{diskLine}";

        var loadText = metrics.LatestSample?.LoadAvg is { } load
            ? string.Create(CultureInfo.InvariantCulture, $"{load.Avg1m:F2} / {load.Avg5m:F2} / {load.Avg15m:F2}")
            : "N/A";
        var uptimeText = SparklineFormatter.FormatDuration(metrics.SystemUptime);
        var sampledText = metrics.LastSampledAt is { } ts
            ? $"<t:{ts.ToUnixTimeSeconds()}:R>"
            : "等待首帧";

        var embed = new EmbedBuilder()
            .WithTitle("🖥️ 宿主机与服务健康监控面板")
            .WithColor(color)
            .WithDescription(description)
            .AddField("💿 OS 版本", NonEmptyOrFallback(Truncate(info.OsVersion, 64), "Unknown"), inline: true)
            .AddField("💽 内核版本", NonEmptyOrFallback(Truncate(info.KernelVersion, 64), "Unknown"), inline: true)
            .AddField("⚙️ .Net Runtime", NonEmptyOrFallback(Truncate(info.DotNetVersion, 64), "Unknown"), inline: true)
            .AddField(info.CpuCount > 0 ? $"⚡ CPU ({info.CpuCount}C)" : "⚡ CPU", SparklineFormatter.FormatCpuFieldValue(metrics), inline: true)
            .AddField("🧠 MEM", SparklineFormatter.FormatMemoryFieldValue(metrics), inline: true)
            .AddField("🔄 SWAP", SparklineFormatter.FormatSwapFieldValue(metrics), inline: true)
            .AddField("LoadAvg (1/5/15m)", loadText, inline: true)
            .AddField("系统运行时间", uptimeText, inline: true)
            .AddField("最近采样", $"{sampledText} ({metrics.SampleCount}/{HostMetricsService.DefaultBufferCapacity})", inline: true)
            .Build();

        var refreshComponent = new ComponentBuilder()
            .WithButton(
                label: "立即刷新",
                customId: DashboardCustomIds.RefreshAll,
                style: ButtonStyle.Secondary,
                emote: new Emoji("🔄"))
            .Build();

        return (embed, refreshComponent);
    }

    /// <summary>渲染通用附属监控面板 Embed（与宿主机面板保持统一 inline 网格风格）。</summary>
    public static Embed BuildCustomPanel(PanelSnapshot panel)
    {
        ArgumentNullException.ThrowIfNull(panel);

        var color = panel.StatusLevel switch
        {
            PanelStatusLevel.Ok => Color.DarkGreen,
            PanelStatusLevel.Degraded => Color.Gold,
            PanelStatusLevel.Critical => Color.Red,
            PanelStatusLevel.Info => Color.Blue,
            _ => Color.Blue,
        };

        var builder = new EmbedBuilder()
            .WithTitle(NonEmptyOrFallback(Truncate(panel.Title, 256), panel.PanelId))
            .WithColor(color);

        if (!string.IsNullOrWhiteSpace(panel.Description))
        {
            builder.WithDescription(Truncate(panel.Description, HealthProtoLimits.MaxPanelDescriptionLength));
        }

        foreach (var field in panel.Fields.Take(HealthProtoLimits.MaxPanelFields))
        {
            builder.AddField(
                NonEmptyOrFallback(Truncate(field.Name, HealthProtoLimits.MaxPanelFieldNameLength), "-"),
                NonEmptyOrFallback(Truncate(field.Value, HealthProtoLimits.MaxPanelFieldValueLength), "N/A"),
                inline: field.Inline);
        }

        return builder.Build();
    }

    /// <summary>
    /// 按每条消息最多 <see cref="MaxBotsPerMessage"/> 个 Bot 渲染多 <see cref="ContainerBuilder"/> 汇总页。
    /// 每个 Bot 占一个独立 <c>Container</c>（保留状态色条），内部无分隔线与按钮；整页文本总预算 ≤ 3800 字符。
    /// </summary>
    public static IReadOnlyList<MessageComponent> BuildBotSummaryPages(
        IReadOnlyList<BotRuntimeSnapshot> bots,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(bots);

        if (bots.Count == 0)
        {
            var emptyPage = new ComponentBuilderV2()
                .WithContainer(container =>
                {
                    container.WithAccentColor(Color.Blue);
                    container.WithTextDisplay("### 🤖 纳管服务状态\n当前尚未登记任何 Bot，等待服务上报接入。");
                })
                .Build();

            return [emptyPage];
        }

        var ordered = bots
            .OrderBy(b => b.BotId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pages = new List<MessageComponent>((ordered.Count + MaxBotsPerMessage - 1) / MaxBotsPerMessage);
        foreach (var chunk in ordered.Chunk(MaxBotsPerMessage))
        {
            pages.Add(BuildBotSummaryPage(chunk, now));
        }

        return pages;
    }

    public static MessageComponent BuildBotListCard(IReadOnlyList<BotRuntimeSnapshot> bots, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        if (bots.Count == 0)
        {
            sb.Append("当前尚未登记任何 Bot。");
        }
        else
        {
            foreach (var bot in bots)
            {
                var (_, badge, label) = DescribeStatus(bot.Status);
                var hb = bot.LastHeartbeatAt is { } ts ? $"<t:{ts.ToUnixTimeSeconds()}:R>" : "无";
                var mute = bot.MutedUntil is { } until && until > now ? " 🔇" : string.Empty;
                var unit = string.IsNullOrWhiteSpace(bot.SystemdUnit) ? "非 systemd" : bot.SystemdUnit;
                sb.AppendLine($"{badge} **{EscapeInline(bot.BotId)}** ({label}{mute}) · PID `{bot.Pid}` · 心跳 {hb} · `{unit}`");
            }
        }

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(Color.Blue);
                container.WithTextDisplay($"### 已登记 Bot 状态（共 {bots.Count} 个）");
                container.WithSeparator();
                container.WithTextDisplay(Truncate(sb.ToString().TrimEnd(), MaxSectionTextChars));
            })
            .Build();
    }

    private static MessageComponent BuildBotSummaryPage(IReadOnlyList<BotRuntimeSnapshot> pageBots, DateTimeOffset now)
    {
        var blocks = new List<(Color AccentColor, string Text)>(pageBots.Count);
        var totalLength = 0;

        foreach (var bot in pageBots)
        {
            var (accentColor, _, _) = DescribeStatus(bot.Status);
            var text = BuildBotBlockText(bot, now, MaxJobsOnCard, MaxJobInfoChars);
            blocks.Add((accentColor, text));
            totalLength += text.Length;
        }

        // 超过整页预算时，优先压缩 Online 健康 Bot 的任务摘要，保留异常/降级 Bot 的完整信息。
        if (totalLength > MaxPageTextChars)
        {
            totalLength = 0;
            for (var i = 0; i < pageBots.Count; i++)
            {
                var bot = pageBots[i];
                var block = blocks[i];
                if (bot.Status == BotHealthStatus.Online)
                {
                    var compact = BuildBotBlockText(bot, now, CompactJobsOnCard, CompactJobInfoChars);
                    block = (block.AccentColor, compact);
                    blocks[i] = block;
                }

                totalLength += block.Text.Length;
            }
        }

        // 极端兜底：确保整页所有 TextDisplay 总字符数严格 ≤ MaxPageTextChars（低于 Discord 4000 硬上限）。
        if (totalLength > MaxPageTextChars)
        {
            var perBotCap = Math.Max(1, MaxPageTextChars / pageBots.Count);
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i].Text.Length > perBotCap)
                {
                    blocks[i] = (blocks[i].AccentColor, Truncate(blocks[i].Text, perBotCap));
                }
            }
        }

        var builder = new ComponentBuilderV2();
        foreach (var (accentColor, text) in blocks)
        {
            builder.WithContainer(container =>
            {
                container.WithAccentColor(accentColor);
                container.WithTextDisplay(text);
            });
        }

        return builder.Build();
    }

    private static string BuildBotBlockText(
        BotRuntimeSnapshot bot,
        DateTimeOffset now,
        int maxJobs,
        int maxJobInfoChars)
    {
        var (_, badge, statusLabel) = DescribeStatus(bot.Status);
        var muteBadge = bot.MutedUntil is { } mutedUntil && mutedUntil > now
            ? $" 🔇 *(静音至 <t:{mutedUntil.ToUnixTimeSeconds()}:R>)*"
            : string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine($"### {badge} {EscapeInline(bot.BotId)} · {statusLabel}{muteBadge}");
        var uptimeText = bot.StartedAt is { } started ? SparklineFormatter.FormatDuration(now - started) : "N/A";
        var heartbeatText = bot.LastHeartbeatAt is { } lastHb ? $"<t:{lastHb.ToUnixTimeSeconds()}:R>" : "无记录";
        var unitText = string.IsNullOrWhiteSpace(bot.SystemdUnit) ? "非 systemd" : $"`{bot.SystemdUnit}`";
        sb.AppendLine($"Unit: {unitText} | 版本: `{Truncate(bot.Version, 32)}`");
        sb.AppendLine($"PID: `{bot.Pid}` | 重启: `{bot.RestartCount}`");
        sb.AppendLine($"运行时长: `{uptimeText}` | 最后心跳: {heartbeatText}");
        if (!string.IsNullOrWhiteSpace(bot.DuplicateConflictWarning))
        {
            sb.AppendLine($"⚠️ **{Truncate(bot.DuplicateConflictWarning, 240)}**");
        }

        var metricsLine = bot.LatestHeartbeat is { } hb
            ? $"**网关**: `{hb.ConnectionState}` (`{hb.LatencyMs} ms`) · **内存**: `{SparklineFormatter.FormatBytes(hb.WorkingSetBytes)}` · **GC 堆**: `{SparklineFormatter.FormatBytes(hb.GcHeapBytes)}` · **线程**: `{hb.ThreadCount}`"
            : "**网关 / 进程指标**: 暂无心跳数据";
        sb.AppendLine(metricsLine);

        AppendJobsSection(sb, bot.Jobs, maxJobs, maxJobInfoChars);
        if (bot.ActiveIncidents.Count > 0)
        {
            sb.AppendLine();
            AppendIncidentsSection(sb, bot.ActiveIncidents);
        }

        return Truncate(sb.ToString().TrimEnd(), MaxSectionTextChars);
    }

    private static void AppendJobsSection(
        StringBuilder sb,
        IReadOnlyList<JobStateSnapshot> jobs,
        int maxJobs,
        int maxJobInfoChars)
    {
        sb.AppendLine($"**定时任务（{jobs.Count}）**");
        if (jobs.Count == 0)
        {
            sb.Append("- 暂无已注册任务");
            return;
        }

        var ordered = jobs
            .OrderByDescending(j => j.IsStuck || j.IsMissed || j.LastSuccess == false)
            .ThenBy(j => j.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var job in ordered.Take(maxJobs))
        {
            var icon = job.IsStuck
                ? "🛑"
                : job.IsMissed
                    ? "⏰"
                    : job.LastSuccess == false
                        ? "❌"
                        : job.IsExecuting
                            ? "🔄"
                            : job.LastSuccess == true
                                ? "✅"
                                : "⏸️";

            var extra = job.IsStuck
                ? "执行超时"
                : job.IsMissed
                    ? "漏调度"
                    : job.LastSuccess == false
                        ? Truncate(job.LastErrorMessage ?? "失败", maxJobInfoChars)
                        : job.LastFormatInfo is { Length: > 0 } info
                            ? Truncate(info, maxJobInfoChars)
                            : (job.IsExecuting ? "执行中" : "待调度");

            var next = job.NextExpectedStartAt is { } n ? $" · 下次 <t:{n.ToUnixTimeSeconds()}:R>" : string.Empty;
            sb.AppendLine($"- {icon} **{EscapeInline(job.DisplayName)}**：{extra}{next}");
        }

        if (ordered.Count > maxJobs)
        {
            sb.Append($"-# 其余 {ordered.Count - maxJobs} 个任务已折叠");
        }
    }

    private static void AppendIncidentsSection(StringBuilder sb, IReadOnlyList<ActiveIncidentSnapshot> incidents)
    {
        sb.AppendLine($"**活跃故障（{incidents.Count}）**");
        foreach (var incident in incidents.Take(MaxIncidentsOnCard))
        {
            var p = $"P{(int)incident.Severity}";
            var count = incident.OccurrenceCount > 1 ? $" ×{incident.OccurrenceCount}" : string.Empty;
            sb.AppendLine($"- **[{p}]** `[{incident.Category}]` {Truncate(incident.Title, 80)}{count} · <t:{incident.LastOccurredAt.ToUnixTimeSeconds()}:R>");
        }

        if (incidents.Count > MaxIncidentsOnCard)
        {
            sb.Append($"-# 其余 {incidents.Count - MaxIncidentsOnCard} 条活跃故障已折叠");
        }
    }

    private static (Color Color, string Badge, string Label) DescribeStatus(BotHealthStatus status) => status switch
    {
        BotHealthStatus.Online => (Color.DarkGreen, "🟢", "在线"),
        BotHealthStatus.Degraded => (Color.Gold, "🟡", "降级"),
        BotHealthStatus.Restarting => (Color.Gold, "🔄", "重启宽限"),
        BotHealthStatus.Offline => (Color.Red, "🔴", "离线"),
        BotHealthStatus.Stopped => (Color.LightGrey, "⚪", "已停服"),
        BotHealthStatus.DuplicateConflict => (Color.Red, "🚨", "双开冲突"),
        _ => (Color.Blue, "❔", status.ToString()),
    };

    private static string EscapeInline(string text) => text.Replace("`", "'");

    private static string NonEmptyOrFallback(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string Truncate(string? value, int maxLength) =>
        HealthProtoLimits.Truncate(value, maxLength) ?? string.Empty;
}
