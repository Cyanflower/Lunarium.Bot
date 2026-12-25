using System.Net;
using Discord;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Moderation.Component;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using Polly.Retry;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>
/// 真实 Discord 写操作网关（封装 DM 提醒、Timeout、公示卡、审单/日志卡收发与原地编辑）。
/// 所有 REST 调用统一走 <see cref="RateLimitedExecutor"/> + <see cref="DiscordRetryPolicy"/>。
/// </summary>
public sealed class DiscordEnforcementGateway : IDiscordEnforcementGateway
{
    private readonly ILogger _logger;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimiter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly IModerationHealthReporter _healthReporter;

    public DiscordEnforcementGateway(
        ILogger logger,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimiter)
        : this(logger, client, rateLimiter, healthReporter: null)
    {
    }

    internal DiscordEnforcementGateway(
        ILogger logger,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimiter,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Enforcement.DiscordEnforcementGateway");
        _client = client;
        _rateLimiter = rateLimiter;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
    }

    public async Task<(bool Sent, string? Error)> SendDmReminderAsync(
        DmReminderPayload payload,
        CancellationToken cancellationToken)
    {
        try
        {
            var user = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync<IUser?>(
                    async _ => (IUser?)_client.GetUser(payload.UserId) ?? await _client.Rest.GetUserAsync(payload.UserId),
                    token),
                cancellationToken);

            if (user is null)
            {
                return (false, "无法找到目标用户");
            }

            var dmChannel = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync(
                    async _ => await user.CreateDMChannelAsync(),
                    token),
                cancellationToken);

            var card = ModerationCardBuilder.BuildDmReminderCard(payload);
            await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync(
                    async _ => await dmChannel.SendMessageAsync(
                        components: card,
                        allowedMentions: AllowedMentions.None),
                    token),
                cancellationToken);

            return (true, null);
        }
        catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.CannotSendMessageToUser || ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.Info("用户关闭私信，第 1 档 DM 提醒未能送达: GuildId={GuildId}, UserId={UserId}",
                payload.GuildId, payload.UserId);
            return (false, "对方已关闭私信或拒收消息");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "发送第 1 档 DM 提醒失败: GuildId={GuildId}, UserId={UserId}",
                payload.GuildId, payload.UserId);
            return (false, ex.Message.Slice(120));
        }
    }

    public async Task<(bool Success, string? Error)> ApplyTimeoutAsync(
        ulong guildId,
        ulong userId,
        TimeSpan duration,
        string auditReason,
        CancellationToken cancellationToken)
    {
        try
        {
            var guildUser = await GetGuildUserAsync(guildId, userId, cancellationToken);
            if (guildUser is null)
            {
                return (false, "目标用户已不在服务器中");
            }

            await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync(
                    async _ => await guildUser.SetTimeOutAsync(
                        duration,
                        new RequestOptions { AuditLogReason = auditReason.Slice(400) }),
                    token),
                cancellationToken);

            _healthReporter.ResolveIncidentIfActive(
                "Discord",
                $"timeout-exec:{guildId}",
                "Discord 禁言/解禁操作已恢复正常");
            return (true, null);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.Warning("禁言被拒绝(403): GuildId={GuildId}, UserId={UserId}", guildId, userId);
            return (false, "Bot 缺少「禁言成员」权限或目标身份组高于 Bot (403)");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "执行禁言失败: GuildId={GuildId}, UserId={UserId}", guildId, userId);
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Warning,
                "Discord 禁言/解禁操作异常",
                $"GuildId={guildId}, UserId={userId} ({ex.GetType().Name}): {ex.Message}",
                $"timeout-exec:{guildId}");
            return (false, ex.Message.Slice(120));
        }
    }

    public async Task<(bool Success, string? Error)> RemoveTimeoutAsync(
        ulong guildId,
        ulong userId,
        string auditReason,
        CancellationToken cancellationToken)
    {
        try
        {
            var guildUser = await GetGuildUserAsync(guildId, userId, cancellationToken);
            if (guildUser is null)
            {
                return (false, "目标用户已不在服务器中");
            }

            await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync(
                    async _ => await guildUser.RemoveTimeOutAsync(
                        new RequestOptions { AuditLogReason = auditReason.Slice(400) }),
                    token),
                cancellationToken);

            _healthReporter.ResolveIncidentIfActive(
                "Discord",
                $"timeout-exec:{guildId}",
                "Discord 禁言/解禁操作已恢复正常");
            return (true, null);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.Warning("解除禁言被拒绝(403): GuildId={GuildId}, UserId={UserId}", guildId, userId);
            return (false, "Bot 缺少「禁言成员」权限或目标身份组高于 Bot (403)");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "解除禁言失败: GuildId={GuildId}, UserId={UserId}", guildId, userId);
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Warning,
                "Discord 禁言/解禁操作异常",
                $"GuildId={guildId}, UserId={userId} ({ex.GetType().Name}): {ex.Message}",
                $"timeout-exec:{guildId}");
            return (false, ex.Message.Slice(120));
        }
    }

    public async Task<(ulong MessageId, string? Error)> SendPublicityAsync(
        ulong channelId,
        PublicityPayload payload,
        CancellationToken cancellationToken)
    {
        var card = ModerationCardBuilder.BuildPublicityCard(payload);
        return await SendCardAsync(channelId, card, cancellationToken);
    }

    /// <summary>向指定频道发送一张 Components V2 卡片。</summary>
    public async Task<(ulong MessageId, string? Error)> SendCardAsync(
        ulong channelId,
        MessageComponent card,
        CancellationToken cancellationToken)
    {
        if (channelId == 0)
        {
            return (0, "未配置目标频道");
        }

        try
        {
            var channel = await GetMessageChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return (0, $"找不到频道 {channelId}");
            }

            var message = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync(
                    async _ => await channel.SendMessageAsync(
                        components: card,
                        allowedMentions: AllowedMentions.None),
                    token),
                cancellationToken);

            return (message.Id, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "发送卡片失败: ChannelId={ChannelId}", channelId);
            return (0, ex.Message.Slice(120));
        }
    }

    /// <summary>判断 Discord API 异常是否为 50083（Thread is archived）。</summary>
    internal static bool IsArchivedThreadException(HttpException ex) =>
        (int?)ex.DiscordCode == 50083;

    /// <summary>原地编辑指定频道内的既有卡片消息（遇 50083 归档帖子时尝试解档后重试一次）。</summary>
    public async Task<bool> EditCardAsync(
        ulong channelId,
        ulong messageId,
        MessageComponent card,
        CancellationToken cancellationToken)
    {
        if (channelId == 0 || messageId == 0)
        {
            return false;
        }

        IMessageChannel? channel = null;
        try
        {
            channel = await GetMessageChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return false;
            }

            await ModifyCardMessageAsync(channel, messageId, card, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpException ex) when (channel is not null && IsArchivedThreadException(ex))
        {
            return await TryUnarchiveAndEditCardAsync(channel, channelId, messageId, card, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "原地更新卡片失败: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
            return false;
        }
    }

    private Task ModifyCardMessageAsync(
        IMessageChannel channel,
        ulong messageId,
        MessageComponent card,
        CancellationToken cancellationToken) =>
        _httpRetryPolicy.ExecuteAsync(
            token => _rateLimiter.WriteAndWaitAsync(
                async _ => await channel.ModifyMessageAsync(messageId, props =>
                {
                    props.Components = card;
                    props.AllowedMentions = AllowedMentions.None;
                }),
                token),
            cancellationToken);

    private async Task<bool> TryUnarchiveAndEditCardAsync(
        IMessageChannel channel,
        ulong channelId,
        ulong messageId,
        MessageComponent card,
        CancellationToken cancellationToken)
    {
        try
        {
            var thread = channel as IThreadChannel;
            if (thread is null)
            {
                var rest = await _httpRetryPolicy.ExecuteAsync(
                    token => _rateLimiter.WriteAndWaitAsync<RestChannel?>(
                        async _ => await _client.Rest.GetChannelAsync(channelId),
                        token),
                    cancellationToken);
                thread = rest as IThreadChannel;
            }

            if (thread is null)
            {
                _logger.Warning("原地更新卡片命中 50083 但目标频道不是帖子: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
                return false;
            }

            if (thread.IsLocked)
            {
                _logger.Info("目标帖子已锁定，跳过自动解档与卡片编辑: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
                return false;
            }

            await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync(
                    async _ => await thread.ModifyAsync(props => props.Archived = false),
                    token),
                cancellationToken);

            await ModifyCardMessageAsync(channel, messageId, card, cancellationToken);
            _logger.Info("目标帖子已自动解档并完成卡片原地更新: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "帖子自动解档并重试更新卡片失败: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
            return false;
        }
    }

    /// <summary>补齐帖子 OP ID（当缓存中 SocketThreadChannel.OwnerId 为 0 时通过 REST 查询一次）。</summary>
    public async Task<ulong> FetchThreadOwnerIdAsync(ulong threadId, CancellationToken cancellationToken)
    {
        try
        {
            var channel = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync<RestChannel?>(
                    async _ => await _client.Rest.GetChannelAsync(threadId),
                    token),
                cancellationToken);

            return channel is RestThreadChannel restThread ? restThread.OwnerId : 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "REST 补齐帖子 OP ID 失败: ThreadId={ThreadId}", threadId);
            return 0;
        }
    }

    private async Task<IGuildUser?> GetGuildUserAsync(ulong guildId, ulong userId, CancellationToken cancellationToken)
    {
        var cached = _client.GetGuild(guildId)?.GetUser(userId);
        if (cached is not null)
        {
            return cached;
        }

        return await _httpRetryPolicy.ExecuteAsync(
            token => _rateLimiter.WriteAndWaitAsync<IGuildUser?>(
                async _ => await _client.Rest.GetGuildUserAsync(guildId, userId),
                token),
            cancellationToken);
    }

    private async Task<IMessageChannel?> GetMessageChannelAsync(ulong channelId, CancellationToken cancellationToken)
    {
        if (_client.GetChannel(channelId) is IMessageChannel socketChannel)
        {
            return socketChannel;
        }

        var rest = await _httpRetryPolicy.ExecuteAsync(
            token => _rateLimiter.WriteAndWaitAsync<RestChannel?>(
                async _ => await _client.Rest.GetChannelAsync(channelId),
                token),
            cancellationToken);

        return rest as IMessageChannel;
    }
}
