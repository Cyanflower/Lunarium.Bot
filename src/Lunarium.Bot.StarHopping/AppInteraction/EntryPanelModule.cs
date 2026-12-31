using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.StarHopping.Component;
using Lunarium.Bot.StarHopping.Model;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.AppInteraction;

/// <summary>入口面板上的按钮交互处理。</summary>
public sealed class EntryPanelModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly BlacklistService _blacklistService;
    private readonly StarLightRoleService _roleService;
    private readonly UserOperationGate _userGate;

    public EntryPanelModule(
        ILogger logger,
        ConfigLoader<StarHoppingConfig> configLoader,
        BlacklistService blacklistService,
        StarLightRoleService roleService,
        UserOperationGate userGate)
    {
        _logger = logger.ForContext("AppInteraction.EntryPanelModule");
        _configLoader = configLoader;
        _blacklistService = blacklistService;
        _roleService = roleService;
        _userGate = userGate;
    }

    [ComponentInteraction(EntryPanelComponent.ClaimRoleCustomId, ignoreGroupNames: true)]
    public async Task ClaimRoleAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Interaction is not SocketMessageComponent component)
            {
                await FollowupAsync(
                    components: MessagePrefab.FunctionFail("当前交互不是消息组件交互"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(
                    components: MessagePrefab.AuthFail("该按钮只能在服务器入口面板中使用"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var config))
            {
                await FollowupAsync(
                    components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            var channelId = component.ChannelId ?? component.Channel?.Id;
            if (config.EntryPanelChannel != channelId
                || config.EntryPanelMessageId == 0
                || component.Message?.Id != config.EntryPanelMessageId)
            {
                track.Warning(
                    "领取身份组被拒绝: 面板消息已失效, GuildId={GuildId}, ChannelId={ChannelId}, MessageId={MessageId}, ConfiguredChannelId={ConfiguredChannelId}, ConfiguredMessageId={ConfiguredMessageId}, UserId={UserId}",
                    guild.Id, channelId, component.Message?.Id, config.EntryPanelChannel, config.EntryPanelMessageId, Context.User.Id);
                await FollowupAsync(
                    components: MessagePrefab.AuthFail("该入口面板已失效，请使用当前入口面板"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            var guildUser = Context.User as IGuildUser ?? guild.GetUser(Context.User.Id);
            if (guildUser is null)
            {
                await FollowupAsync(
                    components: MessagePrefab.FunctionFail("解析服务器成员信息失败"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            // 与黑名单写入/身份组回收串行化，避免检查黑名单后、发放身份组前被插入拉黑操作。
            using var userGate = await _userGate.AcquireAsync(guildUser.Id, CancellationToken.None);

            var now = DateTimeOffset.UtcNow;
            var blacklist = _blacklistService.GetActive(guildUser.Id, now);
            if (blacklist is not null)
            {
                track.Info(
                    "领取身份组被黑名单拦截: GuildId={GuildId}, UserId={UserId}, ExpiresAt={ExpiresAt}",
                    guild.Id, guildUser.Id, blacklist.ExpiresAtUtc);
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(
                        BlacklistMessageFormatter.Format(blacklist, "领取「星辉」身份组"),
                        "### 无法领取身份组"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            var result = await _roleService.GrantAsync(
                guild, guildUser, config.StarLightRoleId, CancellationToken.None);

            switch (result.Status)
            {
                case RoleGrantStatus.Success:
                    track.Info("领取星辉身份组成功: GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                        guild.Id, guildUser.Id, config.StarLightRoleId);
                    await FollowupAsync(
                        components: MessagePrefab.OperateSuccess("已为你发放「星辉」身份组。"),
                        allowedMentions: AllowedMentions.None,
                        ephemeral: true);
                    break;
                case RoleGrantStatus.AlreadyHasRole:
                    await FollowupAsync(
                        components: MessagePrefab.AnyNotifier("你已经拥有「星辉」身份组。", "### 无需重复领取"),
                        allowedMentions: AllowedMentions.None,
                        ephemeral: true);
                    break;
                default:
                    await FollowupAsync(
                        components: MessagePrefab.AnyFail(result.Error ?? "发放身份组失败，请稍后重试", "### 领取失败"),
                        allowedMentions: AllowedMentions.None,
                        ephemeral: true);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理领取身份组交互失败: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
            await TryFollowupErrorAsync();
        }
    }

    private async Task TryFollowupErrorAsync()
    {
        try
        {
            await FollowupAsync(
                components: MessagePrefab.FunctionFail("处理交互时发生内部错误，请稍后重试"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "发送交互错误提示失败: UserId={UserId}", Context.User.Id);
        }
    }
}
