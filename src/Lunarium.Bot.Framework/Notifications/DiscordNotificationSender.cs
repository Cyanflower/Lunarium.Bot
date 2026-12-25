using System.Collections.Concurrent;
using System.Net;

using Discord;
using Discord.Net;
using Discord.WebSocket;

using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Logging;

using Polly.Retry;

namespace Lunarium.Bot.Framework.Notifications;

/// <summary>
/// Framework 级通用 Discord 组件消息投递器抽象（封装频道缓存、重试、可选限速与异常消化）。
/// </summary>
public interface IDiscordNotificationSender
{
    /// <summary>向指定频道发送一条 Component V2 消息；未登录、无效目标或发送失败时返回 <see langword="null"/>。</summary>
    Task<IUserMessage?> SendChannelComponentAsync(
        ulong channelId,
        MessageComponent component,
        AllowedMentions? allowedMentions = null,
        CancellationToken cancellationToken = default);

    /// <summary>编辑指定频道中的既有消息组件；未登录、消息不存在或编辑失败时返回 <see langword="false"/>。</summary>
    Task<bool> TryEditChannelComponentAsync(
        ulong channelId,
        ulong messageId,
        MessageComponent component,
        CancellationToken cancellationToken = default);

    /// <summary>向指定用户发送私信 Component V2 消息；未登录、无效目标或发送失败时返回 <see langword="false"/>。</summary>
    Task<bool> TrySendDirectMessageAsync(
        ulong userId,
        MessageComponent component,
        AllowedMentions? allowedMentions = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 基于 <see cref="DiscordSocketClient"/> 的可靠组件消息投递器。
/// <para>
/// 统一封装 <see cref="IMessageChannel"/> 缓存（404/403 自动淘汰）、<see cref="DiscordRetryPolicy"/> 重试、
/// 可选 <see cref="RateLimitedExecutor"/> 限速以及全异常内部消化，确保通知失败绝不影响业务主流程。
/// </para>
/// </summary>
public sealed class DiscordNotificationSender : IDiscordNotificationSender
{
    private readonly ILogger _logger;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor? _rateLimitedExecutor;
    private readonly AsyncRetryPolicy _retryPolicy;
    private readonly ConcurrentDictionary<ulong, IMessageChannel> _channelCache = new();

    public DiscordNotificationSender(
        ILogger logger,
        DiscordSocketClient client,
        RateLimitedExecutor? rateLimitedExecutor = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(client);

        _logger = logger.ForContext("NotificationSender");
        _client = client;
        _rateLimitedExecutor = rateLimitedExecutor;
        _retryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    public async Task<IUserMessage?> SendChannelComponentAsync(
        ulong channelId,
        MessageComponent component,
        AllowedMentions? allowedMentions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(component);

        if (channelId == 0)
        {
            return null;
        }

        if (!EnsureLoggedIn("频道消息", channelId))
        {
            return null;
        }

        try
        {
            var channel = await GetChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return null;
            }

            var mentions = allowedMentions ?? AllowedMentions.None;
            return await ExecuteAsync(
                _ => channel.SendMessageAsync(components: component, allowedMentions: mentions),
                cancellationToken);
        }
        catch (HttpException ex)
        {
            EvictChannelIfUnavailable(channelId, ex);
            _logger.Error(ex, "向频道发送组件消息失败: ChannelId={ChannelId}, StatusCode={StatusCode}", channelId, ex.HttpCode);
            return null;
        }
        catch (OperationCanceledException ex)
        {
            _logger.Warning(ex, "向频道发送组件消息已取消: ChannelId={ChannelId}", channelId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "向频道发送组件消息失败: ChannelId={ChannelId}", channelId);
            return null;
        }
    }

    public async Task<bool> TryEditChannelComponentAsync(
        ulong channelId,
        ulong messageId,
        MessageComponent component,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(component);

        if (channelId == 0 || messageId == 0)
        {
            return false;
        }

        if (!EnsureLoggedIn("编辑频道消息", channelId))
        {
            return false;
        }

        try
        {
            var channel = await GetChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return false;
            }

            var fetched = await ExecuteAsync<IMessage?>(
                _ => channel.GetMessageAsync(messageId),
                cancellationToken);

            if (fetched is not IUserMessage userMessage)
            {
                _logger.Warning("待编辑的目标消息不存在或非用户消息: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
                return false;
            }

            await ExecuteAsync(
                _ => userMessage.ModifyAsync(properties => properties.Components = component),
                cancellationToken);

            return true;
        }
        catch (HttpException ex)
        {
            EvictChannelIfUnavailable(channelId, ex);
            _logger.Warning(ex, "编辑频道组件消息失败: ChannelId={ChannelId}, MessageId={MessageId}, StatusCode={StatusCode}", channelId, messageId, ex.HttpCode);
            return false;
        }
        catch (OperationCanceledException ex)
        {
            _logger.Warning(ex, "编辑频道组件消息已取消: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "编辑频道组件消息失败: ChannelId={ChannelId}, MessageId={MessageId}", channelId, messageId);
            return false;
        }
    }

    public async Task<bool> TrySendDirectMessageAsync(
        ulong userId,
        MessageComponent component,
        AllowedMentions? allowedMentions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(component);

        if (userId == 0)
        {
            return false;
        }

        if (!EnsureLoggedIn("私信", userId))
        {
            return false;
        }

        try
        {
            var user = await ExecuteAsync<IUser?>(
                async _ => await _client.GetUserAsync(userId),
                cancellationToken);

            if (user is null)
            {
                _logger.Warning("无法获取目标用户以发送私信: UserId={UserId}", userId);
                return false;
            }

            var mentions = allowedMentions ?? AllowedMentions.None;
            await ExecuteAsync(
                _ => user.SendMessageAsync(components: component, allowedMentions: mentions),
                cancellationToken);

            return true;
        }
        catch (OperationCanceledException ex)
        {
            _logger.Warning(ex, "发送私信已取消: UserId={UserId}", userId);
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "向目标用户发送私信失败: UserId={UserId}", userId);
            return false;
        }
    }

    private bool EnsureLoggedIn(string action, ulong targetId)
    {
        if (_client.LoginState == LoginState.LoggedIn)
        {
            return true;
        }

        _logger.Warning("Discord 客户端尚未登录，跳过发送{Action}: TargetId={TargetId}, LoginState={LoginState}", action, targetId, _client.LoginState);
        return false;
    }

    private async Task<IMessageChannel?> GetChannelAsync(ulong channelId, CancellationToken cancellationToken)
    {
        if (_channelCache.TryGetValue(channelId, out var cached))
        {
            return cached;
        }

        var channel = await ExecuteAsync<IChannel?>(
            async _ => await _client.GetChannelAsync(channelId),
            cancellationToken);

        if (channel is IMessageChannel messageChannel)
        {
            _channelCache[channelId] = messageChannel;
            return messageChannel;
        }

        _channelCache.TryRemove(channelId, out _);
        _logger.Warning("目标频道不存在或不是可发消息频道: ChannelId={ChannelId}", channelId);
        return null;
    }

    private void EvictChannelIfUnavailable(ulong channelId, HttpException ex)
    {
        if (ex.HttpCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            _channelCache.TryRemove(channelId, out _);
        }
    }

    private Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        if (_rateLimitedExecutor is not null)
        {
            return _retryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync(action, token),
                cancellationToken);
        }

        return _retryPolicy.ExecuteAsync(action, cancellationToken);
    }

    private Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        if (_rateLimitedExecutor is not null)
        {
            return _retryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync(action, token),
                cancellationToken);
        }

        return _retryPolicy.ExecuteAsync(action, cancellationToken);
    }
}
