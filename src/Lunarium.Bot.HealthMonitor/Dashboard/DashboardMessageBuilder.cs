using System.Globalization;
using System.Text;
using Discord;
using Lunarium.Bot.HealthMonitor.HostMetrics;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Probing;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Dashboard;

/// <summary>展示板与卡片交互按钮的 <c>CustomId</c> 约定（Discord 上限 100 字符）。</summary>
public static class DashboardCustomIds
{
    public const int MaxCustomIdLength = 100;

    public const string RefreshAll = "hm:refresh";
    public const string ProbePrefix = "hm:probe:";
    public const string JobsPrefix = "hm:jobs:";
    public const string RemovePrefix = "hm:remove:";

    public static bool TryBuildBotCustomId(string prefix, string botId, out string customId)
    {
        var candidate = prefix + botId;
        if (string.IsNullOrWhiteSpace(botId) || candidate.Length > MaxCustomIdLength)
        {
            customId = prefix + "too-long";
            return false;
        }

        customId = candidate;
        return true;
    }
}

/// <summary>
/// 展示板与运维详情卡片纯渲染工厂（零网络依赖）。
/// <para>
/// 说明：宿主机系统面板是仓库内对 <c>project_style.md §6.1</c> 的唯一有意识例外，
/// 使用 <see cref="EmbedBuilder"/> 以利用 inline 多列网格；其余全部 Bot 卡片、告警与回复一律使用 <see cref="ComponentBuilderV2"/>。
/// </para>
/// </summary>
public static class DashboardMessageBuilder
{
    private const int MaxJobsOnCard = 8;
    private const int MaxIncidentsOnCard = 5;
    private const int MaxHistoryOnCard = 20;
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

    public static MessageComponent BuildBotCard(BotRuntimeSnapshot bot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(bot);

        var (accentColor, badge, statusLabel) = DescribeStatus(bot.Status);
        var muteBadge = bot.MutedUntil is { } mutedUntil && mutedUntil > now
            ? $" 🔇 *(静音至 <t:{mutedUntil.ToUnixTimeSeconds()}:R>)*"
            : string.Empty;
        var canRemove = bot.Status is BotHealthStatus.Offline or BotHealthStatus.Stopped;

        var headerSb = new StringBuilder();
        headerSb.AppendLine($"### {badge} {EscapeInline(bot.BotId)} · {statusLabel}{muteBadge}");
        var uptimeText = bot.StartedAt is { } started ? SparklineFormatter.FormatDuration(now - started) : "N/A";
        var heartbeatText = bot.LastHeartbeatAt is { } lastHb ? $"<t:{lastHb.ToUnixTimeSeconds()}:R>" : "无记录";
        var unitText = string.IsNullOrWhiteSpace(bot.SystemdUnit) ? "非 systemd" : $"`{bot.SystemdUnit}`";
        headerSb.AppendLine($"Unit: {unitText} | 版本: `{Truncate(bot.Version, 32)}`");
        headerSb.AppendLine($"PID: `{bot.Pid}` | 重启: `{bot.RestartCount}`");
        headerSb.Append($"运行时长: `{uptimeText}` | 最后心跳: {heartbeatText}");
        if (!string.IsNullOrWhiteSpace(bot.DuplicateConflictWarning))
        {
            headerSb.Append($"\n⚠️ **{Truncate(bot.DuplicateConflictWarning, 240)}**");
        }

        var metricsLine = bot.LatestHeartbeat is { } hb
            ? $"**网关**: `{hb.ConnectionState}` (`{hb.LatencyMs} ms`) · **内存**: `{SparklineFormatter.FormatBytes(hb.WorkingSetBytes)}` · **GC 堆**: `{SparklineFormatter.FormatBytes(hb.GcHeapBytes)}` · **线程**: `{hb.ThreadCount}`"
            : "**网关 / 进程指标**: 暂无心跳数据";

        var detailSb = new StringBuilder();
        AppendJobsSection(detailSb, bot.Jobs);
        if (bot.ActiveIncidents.Count > 0)
        {
            detailSb.AppendLine();
            AppendIncidentsSection(detailSb, bot.ActiveIncidents);
        }

        var canProbeId = DashboardCustomIds.TryBuildBotCustomId(DashboardCustomIds.ProbePrefix, bot.BotId, out var probeId);
        var canJobsId = DashboardCustomIds.TryBuildBotCustomId(DashboardCustomIds.JobsPrefix, bot.BotId, out var jobsId);
        var canRemoveId = DashboardCustomIds.TryBuildBotCustomId(DashboardCustomIds.RemovePrefix, bot.BotId, out var removeId);

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(accentColor);
                container.WithTextDisplay(Truncate(headerSb.ToString(), MaxSectionTextChars));
                container.WithSeparator();
                container.WithTextDisplay(metricsLine);
                if (detailSb.Length > 0)
                {
                    container.WithSeparator();
                    container.WithTextDisplay(Truncate(detailSb.ToString().TrimEnd(), MaxSectionTextChars));
                }

                container.WithSeparator();
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "Systemd / 日志",
                        customId: probeId,
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("🩺"),
                        disabled: !canProbeId);
                    row.WithButton(
                        label: "Job 历史",
                        customId: jobsId,
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("📜"),
                        disabled: !canJobsId);
                    row.WithButton(
                        label: "移除卡片",
                        customId: removeId,
                        style: ButtonStyle.Danger,
                        emote: new Emoji("🗑️"),
                        disabled: !canRemove || !canRemoveId);
                });

                if (!canProbeId)
                {
                    container.WithTextDisplay("-# BotId 过长，请使用 `/monitor` 斜杠命令操作。");
                }
            })
            .Build();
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

    public static MessageComponent BuildDiagnosticDetailCard(BotRuntimeSnapshot bot, BotDiagnosticDetail detail)
    {
        Color accent;
        string summary;

        var isUnitRunning = detail.UnitStatus is { } runningStatus
            && string.Equals(runningStatus.ActiveState, "active", StringComparison.OrdinalIgnoreCase)
            && string.Equals(runningStatus.SubState, "running", StringComparison.OrdinalIgnoreCase);

        var isNonSystemdRunning = !detail.IsSystemdManaged
            && !detail.Diagnosis.Summary.Contains("已退出", StringComparison.Ordinal);

        if (bot.Status is BotHealthStatus.Online or BotHealthStatus.Degraded && (isUnitRunning || isNonSystemdRunning))
        {
            accent = bot.Status == BotHealthStatus.Online ? Color.DarkGreen : Color.Gold;

            if (detail.UnitStatus is { } s)
            {
                summary = bot.Status == BotHealthStatus.Online
                    ? $"运行正常（Active={s.ActiveState}/{s.SubState}, PID={s.ExecMainPid}, NRestarts={s.NRestarts}）"
                    : $"进程运行中，当前处于降级态（请检查定时任务或活跃故障；Active={s.ActiveState}/{s.SubState}, PID={s.ExecMainPid}, NRestarts={s.NRestarts}）";
            }
            else
            {
                summary = bot.Status == BotHealthStatus.Online
                    ? $"非 systemd 托管进程；PID={bot.Pid} 运行正常"
                    : $"非 systemd 托管进程；PID={bot.Pid} 运行中（当前处于降级态）";
            }
        }
        else
        {
            accent = detail.Diagnosis.IsGracefulOperatorStop
                ? Color.LightGrey
                : detail.Diagnosis.RecommendedSeverity == IncidentSeverity.Critical
                    ? Color.Red
                    : Color.Orange;
            summary = detail.Diagnosis.Summary;
        }

        var infoSb = new StringBuilder();
        infoSb.AppendLine($"**Bot**: `{bot.BotId}` · **PID**: `{bot.Pid}` · **Unit**: `{(detail.UnitName ?? "无")}`");
        infoSb.AppendLine($"**结论**: {summary}");

        if (detail.UnitStatus is { } status)
        {
            var mem = status.MemoryCurrentBytes is { } b ? SparklineFormatter.FormatBytes(b) : "N/A";
            infoSb.AppendLine(
                $"**状态**: `{status.ActiveState}/{status.SubState}` · Result: `{status.Result}` · Exit: `{status.ExecMainStatus}` · 重启: `{status.NRestarts}` · 内存: `{mem}`");
        }

        var logs = string.IsNullOrWhiteSpace(detail.RecentLogs)
            ? null
            : $"```log\n{Truncate(detail.RecentLogs, SystemdProbe.MaxLogChars)}\n```";

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(accent);
                container.WithTextDisplay($"### 🩺 诊断详情 · {EscapeInline(bot.BotId)}");
                container.WithSeparator();
                container.WithTextDisplay(Truncate(infoSb.ToString().TrimEnd(), MaxSectionTextChars));
                if (logs is not null)
                {
                    container.WithSeparator();
                    container.WithTextDisplay($"**最近日志（最多 {SystemdProbe.MaxLogLines} 行）**\n{logs}");
                }
            })
            .Build();
    }

    public static MessageComponent BuildJobHistoryCard(BotRuntimeSnapshot bot)
    {
        var sb = new StringBuilder();
        if (bot.JobHistory.Count == 0)
        {
            sb.Append("暂无 Job 执行记录。");
        }
        else
        {
            foreach (var record in bot.JobHistory.Take(MaxHistoryOnCard))
            {
                var icon = record.Success ? "✅" : (record.Important ? "🚨" : "❌");
                var summary = record.Success
                    ? (record.FormatInfo ?? "成功")
                    : (record.ErrorMessage ?? record.FormatInfo ?? "失败");
                sb.AppendLine(
                    $"{icon} **{EscapeInline(record.DisplayName)}** · `{record.DurationMs}ms` · <t:{record.FinishedAt.ToUnixTimeSeconds()}:R> — {Truncate(summary, 90)}");
            }
        }

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(Color.Blue);
                container.WithTextDisplay($"### 📜 Job 执行历史 · {EscapeInline(bot.BotId)}（最近 {bot.JobHistory.Count} 条）");
                container.WithSeparator();
                container.WithTextDisplay(Truncate(sb.ToString().TrimEnd(), MaxSectionTextChars));
            })
            .Build();
    }

    private static void AppendJobsSection(StringBuilder sb, IReadOnlyList<JobStateSnapshot> jobs)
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

        foreach (var job in ordered.Take(MaxJobsOnCard))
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
                        ? Truncate(job.LastErrorMessage ?? "失败", 60)
                        : job.LastFormatInfo is { Length: > 0 } info
                            ? Truncate(info, 60)
                            : (job.IsExecuting ? "执行中" : "待调度");

            var next = job.NextExpectedStartAt is { } n ? $" · 下次 <t:{n.ToUnixTimeSeconds()}:R>" : string.Empty;
            sb.AppendLine($"- {icon} **{EscapeInline(job.DisplayName)}**：{extra}{next}");
        }

        if (ordered.Count > MaxJobsOnCard)
        {
            sb.Append($"-# 其余 {ordered.Count - MaxJobsOnCard} 个任务请点击「Job 历史」查看");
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
