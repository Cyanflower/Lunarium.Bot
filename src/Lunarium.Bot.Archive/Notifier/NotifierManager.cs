using System.Collections.Concurrent;
using System.Net;
using System.Text;

using Discord;
using Discord.Net;
using Discord.WebSocket;

using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.Health;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Storage;
using Lunarium.Logging;
using Polly.Retry;

namespace Lunarium.Bot.Archive.Notifier;

/// <summary>
/// 归档状态报告：每轮归档为每个部署服务器维护一条状态消息。
/// <para>
/// 消息发往各服务器的 <see cref="GuildConfig.DashboardChannelId"/>（未配置时回退到全局
/// <c>LogChannelId</c>）；消息 id 持久化在 <see cref="KeyValueStore"/>，
/// 重启后按账本<b>认领</b>既有消息并原地编辑，避免每轮/每次重启都新发一条。
/// </para>
/// </summary>
public sealed class NotifierManager : IAsyncDisposable
{
    private const string LegacyStatusChannelKey = "status:channelId";

    private static string StatusChannelKey(ulong guildId) => $"status:channelId:{guildId}";

    private static string StatusMessageKey(ulong guildId) => $"status:messageId:{guildId}";

    private readonly ILogger _logger;
    private readonly ConfigLoader<ArchiveConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly KeyValueStore _statusStore;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly IArchiveHealthReporter _healthReporter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly Dictionary<ulong, StatusMessageRef> _statusMessages = new();
    private readonly ConcurrentDictionary<ulong, IMessageChannel> _channelCache = new();
    private bool _started;

    internal NotifierManager(
        ILogger logger,
        ConfigLoader<ArchiveConfig> configLoader,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        KeyValueStore statusStore,
        IArchiveHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("Notifier");
        _configLoader = configLoader;
        _client = client;
        _statusStore = statusStore;
        _rateLimitedExecutor = rateLimitedExecutor;
        _healthReporter = healthReporter ?? NullArchiveHealthReporter.Instance;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    #region 生命周期

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _started = true;
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started)
        {
            return;
        }

        _started = false;

        // 防抖队列里的最后一次写入必须落盘：否则重启后会认领不到上一条报告，
        // 把旧报告变成孤儿消息。
        await _statusStore.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
    }

    #endregion

    # region 通知消息

    /// <summary>发送到该服务器的管理频道；未配置频道或发送失败时返回 <c>null</c>。</summary>
    public Task<IUserMessage?> ToStaffChannel(
        MessageComponent message,
        ulong guildId,
        CancellationToken cancellationToken = default,
        AllowedMentions? allowedMentions = null)
        => SendToGuildChannelAsync(
            message,
            guildId,
            resolveChannelId: guildConfig => guildConfig.StaffChannelId,
            channelLabel: "管理频道",
            missingHint: "StaffChannelId = 0",
            cancellationToken: cancellationToken,
            allowedMentions: allowedMentions);

    /// <summary>
    /// 发送到该服务器的审计日志频道（<see cref="GuildConfig.AuditLogChannelId"/>，未配置时回退到
    /// <see cref="GuildConfig.StaffChannelId"/>）；未配置频道或发送失败时返回 <c>null</c>。
    /// </summary>
    public Task<IUserMessage?> ToAuditLogChannel(
        MessageComponent message,
        ulong guildId,
        CancellationToken cancellationToken = default,
        AllowedMentions? allowedMentions = null)
        => SendToGuildChannelAsync(
            message,
            guildId,
            resolveChannelId: guildConfig => guildConfig.ResolveAuditChannelId(),
            channelLabel: "审计日志频道",
            missingHint: "AuditLogChannelId 与 StaffChannelId 均为 0",
            cancellationToken: cancellationToken,
            allowedMentions: allowedMentions);

    private async Task<IUserMessage?> SendToGuildChannelAsync(
        MessageComponent message,
        ulong guildId,
        Func<GuildConfig, ulong> resolveChannelId,
        string channelLabel,
        string missingHint,
        CancellationToken cancellationToken,
        AllowedMentions? allowedMentions)
    {
        if (!_configLoader.Value.GuildConfigs.TryGetValue(guildId, out var guildConfig))
        {
            _logger.Warning("服务器 {GuildId} 不在部署配置中，无法发送通知", guildId);
            return null;
        }

        var channelId = resolveChannelId(guildConfig);
        if (channelId == 0)
        {
            _logger.Warning("服务器 {GuildId} 未配置{ChannelLabel}（{MissingHint}），跳过发送",
                guildId, channelLabel, missingHint);
            return null;
        }

        try
        {
            var channel = await GetMessageChannel(channelId, cancellationToken);
            return await SendToChannel(message, channel, cancellationToken, allowedMentions);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "发送到{ChannelLabel}失败: GuildId={GuildId}, ChannelId={ChannelId}",
                channelLabel, guildId, channelId);
            return null;
        }
    }

    public async Task ToStatusChannel(MessageComponent message, CancellationToken cancellationToken = default)
    {
        var channelId = _configLoader.Value.DeployerConfig.LogChannelId;
        if (channelId == 0)
        {
            return;
        }

        await ToChannel(message, channelId, cancellationToken);
    }
    
    public async Task ToChannel(MessageComponent message, ulong channelId, CancellationToken cancellationToken = default)
    {
        try
        {
            var channel = await GetMessageChannel(channelId, cancellationToken);
            await SendToChannel(message, channel, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "通知发送到目标频道失败");
        }
    }
    
    public async Task<IUserMessage> SendToChannel(
        MessageComponent message,
        IMessageChannel channel,
        CancellationToken cancellationToken,
        AllowedMentions? allowedMentions = null)
    {
        return await _httpRetryPolicy.ExecuteAsync(async () =>
        {
            return await _rateLimitedExecutor.WriteAndWaitAsync(async _ =>
            {
                return await channel.SendMessageAsync(components: message, allowedMentions: allowedMentions);
            }, cancellationToken);
        });
    }

    /// <summary>编辑既有通知消息（告警收尾用）；消息已删除或频道不可用时返回 <c>false</c>。</summary>
    public async Task<bool> TryEditAsync(ulong channelId, ulong messageId, MessageComponent message, CancellationToken cancellationToken)
    {
        try
        {
            var channel = await GetMessageChannel(channelId, cancellationToken);

            var fetched = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync<IMessage>(
                    async _ => await channel.GetMessageAsync(messageId),
                    token),
                cancellationToken);

            if (fetched is not IUserMessage userMessage)
            {
                return false;
            }

            await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync(
                    async _ =>
                    {
                        await userMessage.ModifyAsync(properties => properties.Components = message);
                    },
                    token),
                cancellationToken);

            return true;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "编辑通知消息失败: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
            return false;
        }
    }
    
    private async Task<IMessageChannel> GetMessageChannel(ulong channelId, CancellationToken cancellationToken)
    {
        if (_channelCache.TryGetValue(channelId, out var channel))
        {
            return channel;
        }

        IChannel? result = await _httpRetryPolicy.ExecuteAsync<IChannel?>(async () =>
        {
            return await _rateLimitedExecutor.WriteAndWaitAsync<IChannel?>(async _ =>
            {
                return await _client.GetChannelAsync(channelId);
            }, cancellationToken);
        });

        if (result is IMessageChannel messageChannel)
        {
            _channelCache[channelId] = messageChannel;
            return messageChannel;
        }
        else if (result is null)
        {
            throw new ArgumentNullException($"频道 ID 所指向的频道/线程不存在或无权访问", nameof(channelId));
        }

        throw new ArgumentException($"频道 ID 所指向的频道/线程不是一个可发消息的 IMessageChannel", nameof(channelId));
    }

    #endregion

    #region 状态报告

    public async Task UpdateArchiveStatusReportAsync(
        GuildContext context,
        ArchiveOutcome outcome,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        var channelId = context.Config.ResolveDashboardChannelId(_configLoader.Value.DeployerConfig.LogChannelId);
        if (channelId == 0)
        {
            _logger.Warning("服务器 {GuildId} 未配置仪表盘频道（DashboardChannelId 与 LogChannelId 均为 0），跳过状态报告",
                context.Guild.Id);
            return;
        }

        IMessageChannel channel;
        try
        {
            channel = await GetMessageChannel(channelId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "获取仪表盘频道 {ChannelId} 失败: GuildId={GuildId}", channelId, context.Guild.Id);
            _healthReporter.ReportIncident(
                "Archive",
                IncidentSeverity.Warning,
                $"归档仪表盘更新失败: {context.Guild.Name}",
                $"{ex.GetType().Name}: {ex.Message}",
                $"dashboard-fail:{context.Guild.Id}");
            return;
        }

        var embed = BuildStatusEmbed(context, outcome, duration);

        if (_statusMessages.TryGetValue(context.Guild.Id, out var cached)
            && cached.ChannelId == channel.Id)
        {
            await EditStatusMessageAsync(context.Guild.Name, context.Guild.Id, channel, cached.Message, embed, cancellationToken);
            return;
        }

        _statusMessages.Remove(context.Guild.Id);

        var claimed = await TryClaimStatusMessageAsync(context.Guild.Id, channel, cancellationToken);
        if (claimed is not null)
        {
            _statusMessages[context.Guild.Id] = new StatusMessageRef(channel.Id, claimed);
            await EditStatusMessageAsync(context.Guild.Name, context.Guild.Id, channel, claimed, embed, cancellationToken);
            return;
        }

        await SendStatusMessageAsync(context.Guild.Name, context.Guild.Id, channel, embed, cancellationToken);
    }

    private async Task<IUserMessage?> TryClaimStatusMessageAsync(
        ulong guildId,
        IMessageChannel channel,
        CancellationToken cancellationToken)
    {
        var storedChannelId = _statusStore.Get<ulong>(StatusChannelKey(guildId));
        if (storedChannelId == 0)
        {
            // 兼容旧版全局状态频道账本 key
            storedChannelId = _statusStore.Get<ulong>(LegacyStatusChannelKey);
        }

        var messageId = _statusStore.Get<ulong>(StatusMessageKey(guildId));

        if (storedChannelId == 0 || messageId == 0)
        {
            return null;
        }

        if (storedChannelId != channel.Id)
        {
            _logger.Warning("服务器 {GuildId} 的仪表盘频道已变更 ({OldChannelId} -> {NewChannelId})，重新发送状态报告",
                guildId, storedChannelId, channel.Id);
            _statusStore.Remove(StatusMessageKey(guildId));
            RememberStatusChannel(guildId, channel.Id);
            return null;
        }

        try
        {
            var message = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync<IMessage>(
                    async _ => await channel.GetMessageAsync(messageId),
                    token),
                cancellationToken);

            if (message is IUserMessage userMessage && userMessage.Id == messageId)
            {
                RememberStatusChannel(guildId, channel.Id);
                _logger.Info("已认领服务器 {GuildId} 的既有状态报告消息: {MessageId}", guildId, messageId);
                return userMessage;
            }
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            // 消息已删除，走失效清理
        }

        _logger.Warning("服务器 {GuildId} 的状态报告消息 {MessageId} 已不存在，重新发送", guildId, messageId);
        _statusStore.Remove(StatusMessageKey(guildId));
        return null;
    }

    private async Task SendStatusMessageAsync(
        string guildName,
        ulong guildId,
        IMessageChannel channel,
        Embed embed,
        CancellationToken cancellationToken)
    {
        try
        {
            RememberStatusChannel(guildId, channel.Id);

            var message = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync<IUserMessage>(
                    async _ => await channel.SendMessageAsync(embed: embed),
                    token),
                cancellationToken);

            _statusMessages[guildId] = new StatusMessageRef(channel.Id, message);
            _statusStore.Set(StatusMessageKey(guildId), message.Id);
            await _statusStore.FlushAsync();
            _logger.Info("服务器 {GuildId} 的状态报告已发送: {MessageId}", guildId, message.Id);
            _healthReporter.ResolveIncidentIfActive(
                "Archive",
                $"dashboard-fail:{guildId}",
                $"归档仪表盘已恢复更新: {guildName}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "服务器 {GuildId} 的状态报告发送失败", guildId);
            _healthReporter.ReportIncident(
                "Archive",
                IncidentSeverity.Warning,
                $"归档仪表盘更新失败: {guildName}",
                $"{ex.GetType().Name}: {ex.Message}",
                $"dashboard-fail:{guildId}");
        }
    }

    private async Task EditStatusMessageAsync(
        string guildName,
        ulong guildId,
        IMessageChannel channel,
        IUserMessage message,
        Embed embed,
        CancellationToken cancellationToken)
    {
        try
        {
            await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync(
                    async _ =>
                    {
                        await message.ModifyAsync(props => props.Embed = embed);
                    },
                    token),
                cancellationToken);

            _logger.Info("服务器 {GuildId} 的状态报告已更新", guildId);
            _healthReporter.ResolveIncidentIfActive(
                "Archive",
                $"dashboard-fail:{guildId}",
                $"归档仪表盘已恢复更新: {guildName}");
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            _logger.Warning("服务器 {GuildId} 的状态报告消息已被删除，重新发送", guildId);
            _statusMessages.Remove(guildId);
            _statusStore.Remove(StatusMessageKey(guildId));
            await SendStatusMessageAsync(guildName, guildId, channel, embed, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "服务器 {GuildId} 的状态报告更新失败，下一轮重试", guildId);
            _healthReporter.ReportIncident(
                "Archive",
                IncidentSeverity.Warning,
                $"归档仪表盘更新失败: {guildName}",
                $"{ex.GetType().Name}: {ex.Message}",
                $"dashboard-fail:{guildId}");
        }
    }

    private void RememberStatusChannel(ulong guildId, ulong channelId)
    {
        if (_statusStore.Get<ulong>(StatusChannelKey(guildId)) == channelId)
        {
            return;
        }

        _statusStore.Set(StatusChannelKey(guildId), channelId);
        _logger.Info("服务器 {GuildId} 已记录仪表盘频道: {ChannelId}", guildId, channelId);
    }

    private Embed BuildStatusEmbed(GuildContext context, ArchiveOutcome outcome, TimeSpan duration)
    {
        var limit = context.Config.ArchiveLimit;
        var buffer = ArchiveConfigLimits.LimitExclusiveMax - limit;
        var successful = outcome.Items.Count(x => x.Success);
        var failed = outcome.Items.Count(x => !x.Success);
        var remaining = Math.Max(0, outcome.TotalActiveThreads - successful);

        var builder = new EmbedBuilder()
            .WithTitle("🗂️ 定时归档执行报告")
            .WithFooter($"⏱️ 耗时: {duration.TotalSeconds:F2} 秒 | 间隔: {_configLoader.Value.IntervalMin} 分钟")
            .WithTimestamp(DateTimeOffset.UtcNow);

        var description = new StringBuilder();
        description.AppendLine($"服务器: {context.Guild.Name}({context.Guild.Id})");
        description.AppendLine($"📊 **当前状态概览** (<t:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:R>)");
        description.AppendLine($"> 📈 活跃线程数(归档前): **{outcome.TotalActiveThreads}**");
        description.AppendLine($"> 🎯 活跃线程上限: **{limit}**");
        description.AppendLine($"> 💾 缓冲区大小: **{buffer}**");

        if (outcome.UnreadableCount > 0)
        {
            description.AppendLine($"> ❓ 无法读取最后活跃: **{outcome.UnreadableCount}** 个（本轮按最活跃处理，不会被归档）");
        }

        // 只有「常规未超额且本轮没有优先归档命中」才显示绿色无需操作
        if (!outcome.HasExcessThreads && outcome.PriorityCount == 0)
        {
            builder.WithColor(Color.Green);
            description.AppendLine($"> ✅ 剩余可用额度: **{Math.Max(0, limit - outcome.TotalActiveThreads)}**，无需归档操作");
        }
        else if (outcome.Items.Count == 0)
        {
            builder.WithColor(Color.Orange);
            description.AppendLine($"> 📦 计划归档: **{outcome.PlannedCount}** 个");
            description.AppendLine("> ⚠️ 本轮没有执行归档（无候选或触发安全围栏），请检查日志");
        }
        else
        {
            builder.WithColor(failed > 0 ? Color.Red : Color.Blue);
            description.AppendLine($"> 📦 计划归档: **{outcome.PlannedCount}** 个");
            description.AppendLine($"> ✅ 归档成功: **{successful}** 个");
            description.AppendLine($"> ❌ 归档失败: **{failed}** 个");
            description.AppendLine($"> 📉 归档后预计活跃: **{remaining}**");
        }

        // 优先归档概览统一写在 Description，避免新增 Field 挤占 25 Field 上限
        if (outcome.PriorityCount > 0)
        {
            var suffix = !outcome.HasExcessThreads ? "（常规活跃度未超额）" : string.Empty;
            description.AppendLine($"> ⚡ 优先归档命中: **{outcome.PriorityCount}** 个{suffix}");
        }

        if (outcome.DeferredPriorityCount > 0)
        {
            description.AppendLine($"> ⏭️ 优先归档顺延至下轮: **{outcome.DeferredPriorityCount}** 个");
        }

        if (outcome.SkippedPinnedPriorityCount > 0)
        {
            description.AppendLine($"> 📌 因置顶保护跳过优先归档: **{outcome.SkippedPinnedPriorityCount}** 个");
        }

        if (outcome.NormalSafetyLimitTriggered)
        {
            description.AppendLine("> 🛡️ 普通自动归档触发安全围栏已跳过（优先归档照常执行）");
        }

        builder.WithDescription(description.ToString());

        // 优先项排在最前；同时限制字段数与总字符，保证永不超 25 Field / 6000 字符
        var orderedItems = outcome.Items
            .OrderBy(result => result.Priority is null ? 1 : 0)
            .ToList();

        const int maxFields = 24;
        const int charBudget = 5500;

        var usedChars = description.Length + 100; // 标题/页脚预留
        var displayed = 0;
        var priorityIndex = 0;
        var normalIndex = 0;

        foreach (var result in orderedItems)
        {
            if (displayed >= maxFields)
            {
                break;
            }

            string name;
            string value;

            if (result.Priority is { } priority)
            {
                priorityIndex++;
                var statusIcon = result.Success ? "⚡" : "❌";
                var statusText = result.Success ? "优先归档成功" : "优先归档失败";
                name = $"{statusIcon} {statusText} [{priorityIndex}]";
                value = BuildPriorityResultValue(context, result, priority);
            }
            else
            {
                normalIndex++;
                var statusIcon = result.Success ? "✅" : "❌";
                var statusText = result.Success ? "归档成功" : "归档失败";
                name = $"{statusIcon} {statusText} [{normalIndex}]";
                value = BuildNormalResultValue(context, result);
            }

            // +8 估算字段间额外开销
            if (usedChars + name.Length + value.Length + 8 > charBudget)
            {
                break;
            }

            builder.AddField(name, value, inline: false);
            usedChars += name.Length + value.Length + 8;
            displayed++;
        }

        if (orderedItems.Count > displayed)
        {
            builder.AddField(
                "📄 显示限制",
                $"仅显示前 {displayed} 个结果，总共处理了 {orderedItems.Count} 个线程",
                inline: false);
        }

        _logger.Info("[{GuildName}({GuildId})] 状态报告: 活跃={Active}, 计划归档={Planned}, 成功={Success}, 失败={Failed}, 无法读取={Unreadable}, 优先归档={Priority}, 优先顺延={Deferred}",
            context.Guild.Name, context.Guild.Id, outcome.TotalActiveThreads,
            outcome.PlannedCount, successful, failed, outcome.UnreadableCount,
            outcome.PriorityCount, outcome.DeferredPriorityCount);

        return builder.Build();
    }

    private static string BuildPriorityResultValue(
        GuildContext context,
        ArchiveItemResult result,
        PriorityArchiveEntry priority)
    {
        var author = priority.AuthorId == 0 ? "未知" : $"<@{priority.AuthorId}>";
        var reason = FlattenReason(priority.Reason, 80);
        var lastActive = result.LastActiveAt is { } lastActiveAt
            ? $"<t:{lastActiveAt.ToUnixTimeSeconds()}:R>"
            : "未知";

        var value = $"""
            > - 🔗 https://discord.com/channels/{context.Guild.Id}/{result.Thread.Id}
            > - 👤 作者: {author}
            > - 📝 原因: {reason}
            > - 🕐 最后活跃: {lastActive}
            > - 🆔 ID: `{result.Thread.Id}`
            """;

        if (!result.Success && result.Error is not null)
        {
            value += $"\n> - ⚠️ {DescribeError(result.Error)}";
        }

        return value;
    }

    private static string BuildNormalResultValue(GuildContext context, ArchiveItemResult result)
    {
        var lastActive = result.LastActiveAt is { } lastActiveAt
            ? $"<t:{lastActiveAt.ToUnixTimeSeconds()}:R>"
            : "未知";

        var value = $"""
            > - 🔗 https://discord.com/channels/{context.Guild.Id}/{result.Thread.Id}
            > - 🕐 最后活跃: {lastActive}
            > - 🆔 ID: `{result.Thread.Id}`
            """;

        if (!result.Success && result.Error is not null)
        {
            value += $"\n> - ⚠️ {DescribeError(result.Error)}";
        }

        return value;
    }

    private static string DescribeError(Exception error)
    {
        if (error is HttpException httpException && httpException.HttpCode == HttpStatusCode.Forbidden)
        {
            return "缺少管理线程权限 (403)";
        }

        return error.Message.Slice(200);
    }

    private static string FlattenReason(string reason, int maxLength)
    {
        var flattened = (reason ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return flattened.Length == 0 ? "（未填写）" : flattened.Slice(maxLength);
    }

    #endregion

    #region 内部结构

    private sealed record StatusMessageRef(ulong ChannelId, IUserMessage Message);

    #endregion
}
