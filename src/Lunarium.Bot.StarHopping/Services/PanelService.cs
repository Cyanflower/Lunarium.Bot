using System.Collections.Concurrent;
using System.Net;

using Discord;
using Discord.Net;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.StarHopping.Component;
using Lunarium.Bot.StarHopping.Model;
using Lunarium.Logging;

using Polly.Retry;

namespace Lunarium.Bot.StarHopping.Services;

public sealed record PanelPublishResult(
    bool Success,
    IUserMessage? Message,
    bool Updated,
    string? Error,
    string? Warning);

/// <summary>
/// 入口面板的发布与更新。复用配置中的 <see cref="GuildConfig.EntryPanelMessageId"/> 实现原地更新，
/// 并提供频道级异步锁，避免发布竞态与自动删除互相误删。
/// </summary>
public sealed class PanelService
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly RateLimitedExecutor _rateLimiter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _channelGates = new();
    private readonly ConcurrentDictionary<ulong, ulong> _knownPanelMessages = new();

    public PanelService(
        ILogger logger,
        ConfigLoader<StarHoppingConfig> configLoader,
        RateLimitedExecutor rateLimiter)
    {
        _logger = logger.ForContext("Services.PanelService");
        _configLoader = configLoader;
        _rateLimiter = rateLimiter;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    /// <summary>获取频道级互斥锁（同一频道的面板发布与自动删除串行执行）。</summary>
    public async Task<IDisposable> AcquireChannelGateAsync(ulong channelId, CancellationToken cancellationToken = default)
    {
        var gate = _channelGates.GetOrAdd(channelId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new GateReleaser(gate);
    }

    /// <summary>判断消息是否为某服务器配置入口面板的常驻消息。</summary>
    public bool IsPanelMessage(ulong channelId, ulong messageId)
    {
        if (messageId == 0)
        {
            return false;
        }

        if (_knownPanelMessages.TryGetValue(channelId, out var known) && known == messageId)
        {
            return true;
        }

        foreach (var guildConfig in _configLoader.Value.GuildConfigs.Values)
        {
            if (guildConfig.EntryPanelChannel == channelId && guildConfig.EntryPanelMessageId == messageId)
            {
                return true;
            }
        }

        return false;
    }

    public async Task<PanelPublishResult> PublishAsync(
        SocketGuild guild,
        ulong operatorId,
        CancellationToken cancellationToken = default)
    {
        if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var initialConfig))
        {
            return new PanelPublishResult(false, null, false, "当前配置中并无本服务器配置", null);
        }

        var initialChannelId = initialConfig.EntryPanelChannel;
        if (guild.GetChannel(initialChannelId) is not ITextChannel initialChannel)
        {
            return new PanelPublishResult(false, null, false, "本服务器配置中的入口面板频道不存在或不是文字频道", null);
        }

        using var gate = await AcquireChannelGateAsync(initialChannel.Id, cancellationToken);

        if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var currentConfig)
            || currentConfig.EntryPanelChannel != initialChannel.Id)
        {
            return new PanelPublishResult(false, null, false, "入口面板频道配置已变更，请重试", null);
        }

        var panel = EntryPanelComponent.Panel();

        if (currentConfig.EntryPanelMessageId != 0)
        {
            IMessage? existing = null;
            try
            {
                var messageId = currentConfig.EntryPanelMessageId;
                existing = await ExecuteAsync(
                    _ => initialChannel.GetMessageAsync(messageId),
                    cancellationToken);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
            {
                existing = null;
            }

            if (existing is IUserMessage existingMessage)
            {
                await ExecuteAsync(
                    async _ => await existingMessage.ModifyAsync(props => props.Components = panel),
                    cancellationToken);
                _knownPanelMessages[initialChannel.Id] = existingMessage.Id;

                _logger.Info(
                    "入口面板已原地更新: GuildId={GuildId}, ChannelId={ChannelId}, MessageId={MessageId}, OperatorId={OperatorId}",
                    guild.Id, initialChannel.Id, existingMessage.Id, operatorId);
                return new PanelPublishResult(true, existingMessage, true, null, null);
            }
        }

        var sent = await ExecuteAsync(
            _ => initialChannel.SendMessageAsync(components: panel, allowedMentions: AllowedMentions.None),
            cancellationToken);

        // 先记录到内存索引，再回写配置：即使配置写盘失败，本次进程内也不会把自己的面板删掉。
        _knownPanelMessages[initialChannel.Id] = sent.Id;

        var configErrors = _configLoader.TryUpdate(root =>
        {
            if (root.GuildConfigs.TryGetValue(guild.Id, out var guildConfig)
                && guildConfig.EntryPanelChannel == initialChannel.Id)
            {
                guildConfig.EntryPanelMessageId = sent.Id;
            }
        });

        string? warning = null;
        if (configErrors.Count > 0)
        {
            warning = "入口面板已发送，但消息 ID 回写配置失败，重启后可能需要重新发布：" + string.Join(" | ", configErrors);
            _logger.Warning(
                "入口面板消息 ID 回写配置失败: GuildId={GuildId}, ChannelId={ChannelId}, MessageId={MessageId}, Errors={Errors}",
                guild.Id, initialChannel.Id, sent.Id, warning);
        }

        _logger.Info(
            "入口面板发布成功: GuildId={GuildId}, ChannelId={ChannelId}, MessageId={MessageId}, OperatorId={OperatorId}",
            guild.Id, initialChannel.Id, sent.Id, operatorId);
        return new PanelPublishResult(true, sent, false, null, warning);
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

    private sealed class GateReleaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
