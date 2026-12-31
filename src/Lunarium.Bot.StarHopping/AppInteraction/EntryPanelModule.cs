using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.StarHopping.Component;
using Lunarium.Bot.StarHopping.Model;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.AppInteraction;

/// <summary>入口面板与私信入口消息上的按钮交互处理。</summary>
public sealed class EntryPanelModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly BlacklistService _blacklistService;
    private readonly StarLightRoleService _roleService;
    private readonly IDiscordNotificationSender _notificationSender;

    public EntryPanelModule(
        ILogger logger,
        ConfigLoader<StarHoppingConfig> configLoader,
        BlacklistService blacklistService,
        StarLightRoleService roleService,
        IDiscordNotificationSender notificationSender)
    {
        _logger = logger.ForContext("AppInteraction.EntryPanelModule");
        _configLoader = configLoader;
        _blacklistService = blacklistService;
        _roleService = roleService;
        _notificationSender = notificationSender;
    }

    [ComponentInteraction(EntryPanelComponent.ClaimRoleCustomId, ignoreGroupNames: true)]
    public async Task ClaimRoleAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Interaction is not SocketMessageComponent)
            {
                await FollowupAsync(
                    components: MessagePrefab.FunctionFail("当前交互不是消息组件交互"),
                    ephemeral: true);
                return;
            }

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(
                    components: MessagePrefab.AuthFail("该按钮只能在服务器入口面板中使用"),
                    ephemeral: true);
                return;
            }

            if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var config))
            {
                await FollowupAsync(
                    components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"),
                    ephemeral: true);
                return;
            }

            var guildUser = Context.User as IGuildUser ?? guild.GetUser(Context.User.Id);
            if (guildUser is null)
            {
                await FollowupAsync(
                    components: MessagePrefab.FunctionFail("解析服务器成员信息失败"),
                    ephemeral: true);
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var blacklist = _blacklistService.GetActive(guildUser.Id, now);
            if (blacklist is not null)
            {
                track.Info(
                    "领取身份组被黑名单拦截: GuildId={GuildId}, UserId={UserId}, ExpiresAt={ExpiresAt}",
                    guild.Id, guildUser.Id, blacklist.ExpiresAtUtc);
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(FormatBlacklistMessage(blacklist), "### 无法领取身份组"),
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
                        ephemeral: true);
                    break;
                case RoleGrantStatus.AlreadyHasRole:
                    await FollowupAsync(
                        components: MessagePrefab.AnyNotifier("你已经拥有「星辉」身份组。", "### 无需重复领取"),
                        ephemeral: true);
                    break;
                default:
                    await FollowupAsync(
                        components: MessagePrefab.AnyFail(result.Error ?? "发放身份组失败，请稍后重试", "### 领取失败"),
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

    [ComponentInteraction(EntryPanelComponent.RequestDmEntryCustomId, ignoreGroupNames: true)]
    public async Task RequestDmEntryAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Interaction is not SocketMessageComponent)
            {
                await FollowupAsync(
                    components: MessagePrefab.FunctionFail("当前交互不是消息组件交互"),
                    ephemeral: true);
                return;
            }

            if (Context.Guild is not SocketGuild guild
                || !_configLoader.Value.GuildConfigs.ContainsKey(guild.Id))
            {
                await FollowupAsync(
                    components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"),
                    ephemeral: true);
                return;
            }

            var sent = await _notificationSender.TrySendDirectMessageAsync(
                Context.User.Id,
                EntryPanelComponent.DmEntry(),
                AllowedMentions.None);

            if (!sent)
            {
                track.Warning("发送 DM 入口失败: GuildId={GuildId}, UserId={UserId}",
                    guild.Id, Context.User.Id);
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(
                        "无法向你发送私信。请确认你允许服务器成员私信，或从应用资料页使用「Launch in DM」。",
                        "### 私信发送失败"),
                    ephemeral: true);
                return;
            }

            track.Info("已发送 DM 入口: GuildId={GuildId}, UserId={UserId}", guild.Id, Context.User.Id);
            await FollowupAsync(
                components: MessagePrefab.OperateSuccess("已将星图入口发送到你的私信，请前往私信点击按钮进入。"),
                ephemeral: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理 DM 入口交互失败: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
            await TryFollowupErrorAsync();
        }
    }

    private static string FormatBlacklistMessage(BlacklistEntry entry)
    {
        var expiry = entry.ExpiresAtUtc is { } expiresAt
            ? $"<t:{expiresAt.ToUnixTimeSeconds()}:f>（<t:{expiresAt.ToUnixTimeSeconds()}:R>）"
            : "永久";
        var reason = string.IsNullOrWhiteSpace(entry.Reason) ? "未填写原因" : entry.Reason;

        return $"""
        你已被列入黑名单，暂时无法领取「星辉」身份组。
        - 原因: {reason}
        - 到期时间: {expiry}
        """;
    }

    private async Task TryFollowupErrorAsync()
    {
        try
        {
            await FollowupAsync(
                components: MessagePrefab.FunctionFail("处理交互时发生内部错误，请稍后重试"),
                ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "发送交互错误提示失败: UserId={UserId}", Context.User.Id);
        }
    }
}
