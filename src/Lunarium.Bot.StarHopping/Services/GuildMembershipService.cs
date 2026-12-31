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

/// <summary>通过 REST 实时核验用户是否为已配置服务器的成员。</summary>
public sealed class GuildMembershipService
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimiter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;

    public GuildMembershipService(
        ILogger logger,
        ConfigLoader<StarHoppingConfig> configLoader,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimiter)
    {
        _logger = logger.ForContext("Services.GuildMembershipService");
        _configLoader = configLoader;
        _client = client;
        _rateLimiter = rateLimiter;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    /// <summary>返回用户属于成员且 Bot 当前连接的已配置服务器 ID 列表（通过 REST 实时核验）。</summary>
    public async Task<IReadOnlyList<ulong>> GetMemberGuildIdsAsync(
        ulong userId,
        CancellationToken cancellationToken = default)
    {
        var memberGuildIds = new List<ulong>();

        foreach (var guildId in _configLoader.Value.GuildConfigs.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_client.GetGuild(guildId) is null)
            {
                continue;
            }

            try
            {
                await _httpRetryPolicy.ExecuteAsync(
                    token => _rateLimiter.WriteAndWaitAsync(
                        async _ => await _client.Rest.GetGuildUserAsync(guildId, userId),
                        token),
                    cancellationToken);
                memberGuildIds.Add(guildId);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
            {
                // 不是该服务器成员
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
            {
                _logger.Warning(ex, "查询成员资格被拒绝(403): GuildId={GuildId}, UserId={UserId}", guildId, userId);
            }
        }

        return memberGuildIds;
    }
}
