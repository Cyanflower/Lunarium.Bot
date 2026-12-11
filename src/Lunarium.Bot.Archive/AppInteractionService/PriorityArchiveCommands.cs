using System.Net;
using System.Text;

using Discord;
using Discord.Interactions;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;

using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Archive.Notifier;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Common.UID;
using Lunarium.Logging;

using Polly.Retry;

namespace Lunarium.Bot.Archive.AppInteractionService;

/// <summary>
/// 优先归档管理命令：添加 / 移除 / 列表。
/// <para>文件级说明：优先归档会让帖子在下一轮归档时被无条件归档，且不受普通安全围栏限制。</para>
/// </summary>
[Group("优先归档", "管理本服务器的优先归档帖子")]
public sealed class PriorityArchiveCommands : InteractionModuleBase<SocketInteractionContext>
{
    private const int MaxReasonLength = 200;

    private readonly ILogger _logger;
    private readonly ConfigLoader<ArchiveConfig> _configLoader;
    private readonly PriorityArchiveService _priorityArchive;
    private readonly PinnedMonitoring _pinnedMonitoring;
    private readonly NotifierManager _notifier;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly AsyncRetryPolicy _httpRetryPolicy;

    public PriorityArchiveCommands(
        ILogger logger,
        ConfigLoader<ArchiveConfig> configLoader,
        PriorityArchiveService priorityArchive,
        PinnedMonitoring pinnedMonitoring,
        NotifierManager notifier,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor)
    {
        _logger = logger.ForContext("AppInteraction.PriorityArchive");
        _configLoader = configLoader;
        _priorityArchive = priorityArchive;
        _pinnedMonitoring = pinnedMonitoring;
        _notifier = notifier;
        _client = client;
        _rateLimitedExecutor = rateLimitedExecutor;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    [SlashCommand("添加", "添加或更新优先归档帖子")]
    public async Task AddAsync(
        [Summary("帖子", "帖子 ID、频道提及或 Discord 链接")] string thread,
        [Summary("原因", "优先归档原因（不超过 200 字）")] string reason,
        [Summary("时长", "可选，例如 30m、12h、7d、1d12h；不填表示永久")] string? duration = null)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"), ephemeral: true);
                return;
            }

            var guildConfig = await ValidateAsync(guild);
            if (guildConfig is null)
            {
                return;
            }

            if (!PriorityArchiveInputParser.TryParseThreadTarget(thread, out var threadId, out var urlGuildId, out var targetError))
            {
                await FollowupAsync(components: MessagePrefab.AnyFail(targetError, "### 输入无效"), ephemeral: true);
                return;
            }

            if (urlGuildId is { } linkedGuildId && linkedGuildId != guild.Id)
            {
                await FollowupAsync(components: MessagePrefab.AuthFail("链接指向其他服务器，不能跨服添加优先归档"), ephemeral: true);
                return;
            }

            var trimmedReason = reason?.Trim() ?? string.Empty;
            if (trimmedReason.Length == 0)
            {
                await FollowupAsync(components: MessagePrefab.AnyFail("原因不能为空", "### 输入无效"), ephemeral: true);
                return;
            }

            if (trimmedReason.Length > MaxReasonLength)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyFail($"原因不能超过 {MaxReasonLength} 字", "### 输入无效"),
                    ephemeral: true);
                return;
            }

            if (!PriorityArchiveInputParser.TryParseDuration(duration, out var parsedDuration, out var durationError))
            {
                await FollowupAsync(components: MessagePrefab.AnyFail(durationError, "### 输入无效"), ephemeral: true);
                return;
            }

            var threadChannel = await GetThreadChannelAsync(track, threadId);
            if (threadChannel is null)
            {
                return;
            }

            if (threadChannel.GuildId != guild.Id)
            {
                await FollowupAsync(components: MessagePrefab.AuthFail("目标帖子不属于当前服务器"), ephemeral: true);
                return;
            }

            // 置顶保护始终高于优先归档：置顶帖与待处理置顶告警都不允许加入
            if (threadChannel.Flags.HasFlag(ChannelFlags.Pinned))
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyNotifier(
                        "该帖子处于置顶状态，置顶保护的优先级高于优先归档，不能添加为优先归档",
                        "### 置顶保护生效"),
                    ephemeral: true);
                return;
            }

            if (_pinnedMonitoring.HasPendingAlertForThread(guild.Id, threadChannel.Id))
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyNotifier(
                        "该帖子存在待处理的置顶监控告警，请先处理告警后再添加优先归档",
                        "### 置顶监控生效"),
                    ephemeral: true);
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var entry = new PriorityArchiveEntry
            {
                ThreadId = threadChannel.Id,
                AuthorId = threadChannel.OwnerId,
                AddedBy = Context.User.Id,
                AddedAt = now,
                Reason = trimmedReason,
                ExpireAt = parsedDuration is { } validDuration ? now + validDuration : null
            };

            var result = await _priorityArchive.AddOrUpdateAsync(guild.Id, entry, CancellationToken.None);

            IUserMessage? auditMessage = null;
            try
            {
                auditMessage = await _notifier.ToStaffChannel(
                    NotifierComponent.PriorityArchiveAdded(guild.Id, entry, result.IsUpdated),
                    guild.Id,
                    cancellationToken: CancellationToken.None,
                    allowedMentions: AllowedMentions.None);
            }
            catch (Exception ex)
            {
                track.Error(ex, "{Command} 发送审计卡片失败: GuildId={GuildId}, ThreadId={ThreadId}",
                    "添加", guild.Id, entry.ThreadId);
            }

            var summary = new StringBuilder();
            summary.AppendLine(result.IsUpdated ? "已更新优先归档" : "已新增优先归档");
            summary.AppendLine($"- 帖子: <#{entry.ThreadId}>");
            summary.AppendLine($"- 作者: {(entry.AuthorId == 0 ? "未知" : $"<@{entry.AuthorId}>")}");
            summary.AppendLine($"- 到期时间: {(entry.ExpireAt is { } expireAt ? $"<t:{expireAt.ToUnixTimeSeconds()}:F>" : "永久")}");

            if (threadChannel.IsArchived)
            {
                summary.AppendLine("- 该帖当前已归档，到期前若重新活跃将被优先归档");
            }

            if (guildConfig.StaffChannelId == 0 || auditMessage is null)
            {
                summary.AppendLine("⚠️ 未配置管理频道（或发送失败），未发送审计卡片");
            }

            track.Info("{Command} 优先归档已保存: GuildId={GuildId}, ThreadId={ThreadId}, UserId={UserId}, Updated={Updated}, ExpireAt={ExpireAt}",
                "添加", guild.Id, entry.ThreadId, Context.User.Id, result.IsUpdated, entry.ExpireAt);

            await FollowupAsync(components: MessagePrefab.OperateSuccess(summary.ToString()), ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 添加优先归档失败: GuildId={GuildId}, UserId={UserId}",
                "添加", Context.Guild?.Id, Context.User.Id);
            await ReplyErrorAsync("添加优先归档时发生内部错误");
        }
    }

    [SlashCommand("移除", "移除优先归档记录（不会解除帖子当前的归档状态）")]
    public async Task RemoveAsync(
        [Summary("帖子", "帖子 ID、频道提及或 Discord 链接")] string thread)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"), ephemeral: true);
                return;
            }

            var guildConfig = await ValidateAsync(guild);
            if (guildConfig is null)
            {
                return;
            }

            if (!PriorityArchiveInputParser.TryParseThreadTarget(thread, out var threadId, out var urlGuildId, out var targetError))
            {
                await FollowupAsync(components: MessagePrefab.AnyFail(targetError, "### 输入无效"), ephemeral: true);
                return;
            }

            if (urlGuildId is { } linkedGuildId && linkedGuildId != guild.Id)
            {
                await FollowupAsync(components: MessagePrefab.AuthFail("链接指向其他服务器，不能跨服移除优先归档"), ephemeral: true);
                return;
            }

            // 移除只查本地记录，不请求 Discord 校验帖子是否存在，也不解除归档
            var result = await _priorityArchive.RemoveAsync(guild.Id, threadId, CancellationToken.None);

            if (!result.Removed || result.Entry is null)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyNotifier("该帖子不在优先归档列表中", "### 未找到"),
                    ephemeral: true);
                return;
            }

            IUserMessage? auditMessage = null;
            try
            {
                auditMessage = await _notifier.ToStaffChannel(
                    NotifierComponent.PriorityArchiveRemoved(guild.Id, result.Entry, Context.User.Id),
                    guild.Id,
                    cancellationToken: CancellationToken.None,
                    allowedMentions: AllowedMentions.None);
            }
            catch (Exception ex)
            {
                track.Error(ex, "{Command} 发送审计卡片失败: GuildId={GuildId}, ThreadId={ThreadId}",
                    "移除", guild.Id, threadId);
            }

            var summary = new StringBuilder();
            summary.AppendLine("已移除优先归档");
            summary.AppendLine($"- 帖子: <#{result.Entry.ThreadId}>");
            summary.AppendLine("- 该操作仅移除优先归档记录，不会解除帖子当前的归档状态");

            if (guildConfig.StaffChannelId == 0 || auditMessage is null)
            {
                summary.AppendLine("⚠️ 未配置管理频道（或发送失败），未发送审计卡片");
            }

            track.Info("{Command} 优先归档已移除: GuildId={GuildId}, ThreadId={ThreadId}, UserId={UserId}",
                "移除", guild.Id, threadId, Context.User.Id);

            await FollowupAsync(components: MessagePrefab.OperateSuccess(summary.ToString()), ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 移除优先归档失败: GuildId={GuildId}, UserId={UserId}",
                "移除", Context.Guild?.Id, Context.User.Id);
            await ReplyErrorAsync("移除优先归档时发生内部错误");
        }
    }

    [SlashCommand("列表", "查看本服务器当前有效的优先归档")]
    public async Task ListAsync(
        [Summary("作者", "仅显示该作者的优先归档（可选）")] IUser? author = null)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"), ephemeral: true);
                return;
            }

            var guildConfig = await ValidateAsync(guild);
            if (guildConfig is null)
            {
                return;
            }

            var entries = _priorityArchive.ListActive(guild.Id, DateTimeOffset.UtcNow, author?.Id);
            track.Info("{Command} 查询优先归档列表: GuildId={GuildId}, UserId={UserId}, Count={Count}, AuthorId={AuthorId}",
                "列表", guild.Id, Context.User.Id, entries.Count, author?.Id);

            await FollowupAsync(
                components: NotifierComponent.PriorityArchiveList(guild.Name, entries, author?.Id),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 查询优先归档列表失败: GuildId={GuildId}, UserId={UserId}",
                "列表", Context.Guild?.Id, Context.User.Id);
            await ReplyErrorAsync("查询优先归档列表时发生内部错误");
        }
    }

    /// <summary>
    /// 统一的鉴权顺序：服务器 → 已部署配置 → 频道收窄（必须在 MaintainerBypass 之前）→ 维护者绕过 → 管理身份组。
    /// </summary>
    private async Task<GuildConfig?> ValidateAsync(SocketGuild guild)
    {
        if (!_configLoader.Value.DeployGuildConfig.TryGetValue(guild.Id, out var guildConfig))
        {
            await FollowupAsync(components: MessagePrefab.ConfigFail("当前服务器尚未配置归档"), ephemeral: true);
            return null;
        }

        var failure = await RuleEngine.ValidateAsync(
            Context,
            [
                .. StaffChannelGuard.RulesFor(_configLoader, guild.Id),
                new BaseRuleSet.MaintainerBypass(BuildBypassSet()),
                new BaseRuleSet.RequireRole(guildConfig.StaffRoleIds.ToHashSet())
            ]);

        if (failure is not null)
        {
            await FollowupAsync(components: failure, ephemeral: true);
            return null;
        }

        return guildConfig;
    }

    private async Task<RestThreadChannel?> GetThreadChannelAsync(TrackScope track, ulong threadId)
    {
        try
        {
            var channel = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync<RestChannel?>(
                    async _ => await _client.Rest.GetChannelAsync(threadId),
                    token),
                CancellationToken.None);

            if (channel is not RestThreadChannel thread)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyFail("目标频道不是帖子（线程）", "### 输入无效"),
                    ephemeral: true);
                return null;
            }

            return thread;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            track.Warning("获取帖子失败(404): ThreadId={ThreadId}", threadId);
            await FollowupAsync(
                components: MessagePrefab.AnyFail("找不到该帖子，可能已被删除或无权访问", "### 未找到"),
                ephemeral: true);
            return null;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            track.Warning("获取帖子被拒绝(403): ThreadId={ThreadId}", threadId);
            await FollowupAsync(
                components: MessagePrefab.AnyFail("Bot 无权访问该帖子，请检查频道权限", "### 鉴权失败"),
                ephemeral: true);
            return null;
        }
        catch (Exception ex)
        {
            track.Error(ex, "获取帖子信息失败: ThreadId={ThreadId}", threadId);
            await FollowupAsync(
                components: MessagePrefab.FunctionFail("获取帖子信息失败"),
                ephemeral: true);
            return null;
        }
    }

    private HashSet<ulong> BuildBypassSet()
        => _configLoader.Value.DeployerConfig.DeployerIds
            .Append(_configLoader.Value.DeployerConfig.MaintainerId)
            .ToHashSet();

    private async Task ReplyErrorAsync(string message)
    {
        try
        {
            if (Context.Interaction.HasResponded)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail(message), ephemeral: true);
            }
            else
            {
                await RespondAsync(components: MessagePrefab.FunctionFail(message), ephemeral: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "回报优先归档命令错误时再次失败");
        }
    }
}
