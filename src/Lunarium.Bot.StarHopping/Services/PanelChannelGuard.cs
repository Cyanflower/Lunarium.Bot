using System.Collections.Concurrent;
using System.Net;

using Discord;
using Discord.Net;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.StarHopping.Model;
using Lunarium.Logging;

using Polly.Retry;

namespace Lunarium.Bot.StarHopping.Services;

/// <summary>
/// 入口面板所在频道的自动删除守卫：除入口面板消息、系统消息、维护组与 StaffRoleIds 成员的消息外，
/// 所有新消息（包括 Bot 自己的消息）一律删除；并在启动/重连时对最近消息做一次补偿扫描。
/// </summary>
public sealed class PanelChannelGuard
{
    private const int SweepMessageLimit = 100;
    private static readonly TimeSpan ForbiddenLogInterval = TimeSpan.FromMinutes(1);

    private readonly ILogger _logger;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly PanelService _panelService;
    private readonly RateLimitedExecutor _rateLimiter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastForbiddenLogAt = new();

    public PanelChannelGuard(
        ILogger logger,
        ConfigLoader<StarHoppingConfig> configLoader,
        DiscordSocketClient client,
        PanelService panelService,
        RateLimitedExecutor rateLimiter)
    {
        _logger = logger.ForContext("Services.PanelChannelGuard");
        _configLoader = configLoader;
        _client = client;
        _panelService = panelService;
        _rateLimiter = rateLimiter;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    /// <summary>
    /// 仅普通用户/Bot 内容消息（含回复与斜杠/右键命令回复）参与自动删除；
    /// 加入/置顶/线程等系统消息不处理。
    /// </summary>
    internal static bool IsEligibleMessageType(MessageType type)
        => type is MessageType.Default
            or MessageType.Reply
            or MessageType.ApplicationCommand
            or MessageType.ContextMenuCommand;

    public async Task HandleMessageAsync(SocketMessage message)
    {
        try
        {
            if (message.Channel is not SocketGuildChannel guildChannel)
            {
                return;
            }

            if (!IsEligibleMessageType(message.Type))
            {
                return;
            }

            var guild = guildChannel.Guild;
            if (!TryGetActiveConfig(guild.Id, message.Channel.Id, out var initialConfig))
            {
                return;
            }

            using var gate = await _panelService.AcquireChannelGateAsync(message.Channel.Id);
            if (!TryGetActiveConfig(guild.Id, message.Channel.Id, out var config))
            {
                return;
            }

            if (_panelService.IsPanelMessage(message.Channel.Id, message.Id))
            {
                return;
            }

            if (await IsExemptAsync(message, guild, config, CancellationToken.None))
            {
                return;
            }

            await DeleteMessageAsync(message.Channel, message.Id, config, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "自动删除消息处理异常: ChannelId={ChannelId}, MessageId={MessageId}",
                message.Channel?.Id, message.Id);
        }
    }

    /// <summary>对已发布入口面板的频道扫描最近消息，清理 Bot 离线期间遗漏的未豁免消息。</summary>
    public async Task SweepConfiguredChannelsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var (guildId, initialConfig) in _configLoader.Value.GuildConfigs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (initialConfig.EntryPanelChannel == 0 || initialConfig.EntryPanelMessageId == 0)
            {
                continue;
            }

            var guild = _client.GetGuild(guildId);
            if (guild is null)
            {
                continue;
            }

            if (guild.GetChannel(initialConfig.EntryPanelChannel) is not IMessageChannel channel)
            {
                continue;
            }

            try
            {
                using var gate = await _panelService.AcquireChannelGateAsync(channel.Id, cancellationToken);
                if (!TryGetActiveConfig(guildId, channel.Id, out var config))
                {
                    continue;
                }

                var messages = await ExecuteAsync(
                    async _ => (IReadOnlyCollection<IMessage>)(await channel
                        .GetMessagesAsync(SweepMessageLimit, CacheMode.AllowDownload)
                        .FlattenAsync()).ToList(),
                    cancellationToken);

                var deleted = 0;
                foreach (var message in messages)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!IsEligibleMessageType(message.Type))
                    {
                        continue;
                    }

                    if (_panelService.IsPanelMessage(channel.Id, message.Id))
                    {
                        continue;
                    }

                    if (await IsExemptAsync(message, guild, config, cancellationToken))
                    {
                        continue;
                    }

                    if (await DeleteMessageAsync(channel, message.Id, config, cancellationToken))
                    {
                        deleted++;
                    }
                }

                if (deleted > 0)
                {
                    _logger.Info("入口面板频道补偿清理完成: GuildId={GuildId}, ChannelId={ChannelId}, Scanned={Scanned}, Deleted={Deleted}",
                        guildId, channel.Id, messages.Count, deleted);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "扫描入口面板频道失败: GuildId={GuildId}, ChannelId={ChannelId}",
                    guildId, initialConfig.EntryPanelChannel);
            }
        }
    }

    private bool TryGetActiveConfig(ulong guildId, ulong channelId, out GuildConfig config)
    {
        if (_configLoader.Value.GuildConfigs.TryGetValue(guildId, out var candidate)
            && candidate.EntryPanelMessageId != 0
            && candidate.EntryPanelChannel == channelId)
        {
            config = candidate;
            return true;
        }

        config = null!;
        return false;
    }

    private async Task<bool> IsExemptAsync(
        IMessage message,
        SocketGuild guild,
        GuildConfig config,
        CancellationToken cancellationToken)
    {
        var authorId = message.Author.Id;
        var maintainers = _configLoader.Value.DeployerConfig.GetMaintainerIds();
        if (maintainers.Contains(authorId))
        {
            return true;
        }

        if (config.StaffRoleIds.Count == 0)
        {
            return false;
        }

        var staffRoleIds = config.StaffRoleIds.ToHashSet();

        if (message.Author is IGuildUser authorGuildUser)
        {
            return authorGuildUser.RoleIds.Any(staffRoleIds.Contains);
        }

        IGuildUser? cachedGuildUser = guild.GetUser(authorId);
        if (cachedGuildUser is not null)
        {
            return cachedGuildUser.RoleIds.Any(staffRoleIds.Contains);
        }

        // 扫描到的 REST 消息作者可能不是 guild user；补查一次成员角色，失败时保守跳过删除。
        try
        {
            IGuild guildReference = guild;
            IGuildUser? fetched = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimiter.WriteAndWaitAsync(
                    async _ => await guildReference.GetUserAsync(authorId, CacheMode.AllowDownload),
                    token),
                cancellationToken);
            return fetched is not null && fetched.RoleIds.Any(staffRoleIds.Contains);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "无法确认消息作者身份组，跳过自动删除: GuildId={GuildId}, AuthorId={AuthorId}, MessageId={MessageId}",
                guild.Id, authorId, message.Id);
            return true;
        }
    }

    private async Task<bool> DeleteMessageAsync(
        IMessageChannel channel,
        ulong messageId,
        GuildConfig config,
        CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(
                async _ => await channel.DeleteMessageAsync(messageId),
                cancellationToken);
            return true;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            LogForbiddenThrottled(channel.Id, config, ex);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "自动删除消息失败: ChannelId={ChannelId}, MessageId={MessageId}",
                channel.Id, messageId);
            return false;
        }
    }

    private void LogForbiddenThrottled(ulong channelId, GuildConfig config, HttpException ex)
    {
        var now = DateTimeOffset.UtcNow;
        if (_lastForbiddenLogAt.TryGetValue(channelId, out var last) && now - last < ForbiddenLogInterval)
        {
            return;
        }

        _lastForbiddenLogAt[channelId] = now;
        _logger.Warning(ex,
            "自动删除消息被拒绝(403)，请确认 Bot 在频道拥有「管理消息」权限: ChannelId={ChannelId}, StaffRoleCount={StaffRoleCount}",
            channelId, config.StaffRoleIds.Count);
    }

    private Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        return _httpRetryPolicy.ExecuteAsync(
            token => _rateLimiter.WriteAndWaitAsync(action, token),
            cancellationToken);
    }

    private Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        return _httpRetryPolicy.ExecuteAsync(
            token => _rateLimiter.WriteAndWaitAsync(action, token),
            cancellationToken);
    }
}
