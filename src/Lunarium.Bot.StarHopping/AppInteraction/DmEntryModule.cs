using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.StarHopping.Component;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.AppInteraction;

/// <summary>私信中的星图入口命令与面板按钮。</summary>
[CommandContextType(InteractionContextType.BotDm)]
public sealed class DmEntryModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly BlacklistService _blacklistService;
    private readonly StarLightRoleService _roleService;
    private readonly UserOperationGate _userGate;

    public DmEntryModule(
        ILogger logger,
        BlacklistService blacklistService,
        StarLightRoleService roleService,
        UserOperationGate userGate)
    {
        _logger = logger.ForContext("AppInteraction.DmEntryModule");
        _blacklistService = blacklistService;
        _roleService = roleService;
        _userGate = userGate;
    }

    [SlashCommand("星图", "在私信中打开星图入口面板")]
    public async Task OpenEntryPanelAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (Context.Guild is not null || Context.Channel is not IDMChannel)
            {
                track.Warning("星图命令被拒绝: 非私信上下文, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                    Context.Guild?.Id, Context.Channel?.Id, Context.User.Id);
                await RespondAsync(
                    components: MessagePrefab.AuthFail("该命令只能在私信中使用"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            await DeferAsync(ephemeral: false);

            var memberGuildIds = await _roleService.GetMemberGuildIdsAsync(Context.User.Id, CancellationToken.None);
            if (memberGuildIds.Count == 0)
            {
                track.Warning("星图命令被拒绝: 用户不是已配置服务器成员, UserId={UserId}", Context.User.Id);
                await FollowupAsync(
                    components: MessagePrefab.AuthFail("你不是已配置服务器的成员，无法使用该命令"),
                    allowedMentions: AllowedMentions.None);
                return;
            }

            track.Info("私信星图入口面板已发送: UserId={UserId}, MemberGuildCount={MemberGuildCount}, GuildIds={GuildIds}",
                Context.User.Id, memberGuildIds.Count, string.Join(",", memberGuildIds));
            await FollowupAsync(
                components: EntryPanelComponent.DmPanel(),
                allowedMentions: AllowedMentions.None);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "打开私信星图入口失败: UserId={UserId}", Context.User.Id);
            await TryRespondErrorAsync();
        }
    }

    [ComponentInteraction(EntryPanelComponent.DmClaimRoleCustomId, ignoreGroupNames: true)]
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
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            if (Context.Guild is not null || Context.Channel is not IDMChannel)
            {
                track.Warning("私信领取身份组被拒绝: 非私信上下文, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                    Context.Guild?.Id, Context.Channel?.Id, Context.User.Id);
                await FollowupAsync(
                    components: MessagePrefab.AuthFail("该按钮只能在私信入口面板中使用"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            // 与黑名单写入/身份组回收串行化，避免检查黑名单后、发放身份组前被插入拉黑操作。
            using var userGate = await _userGate.AcquireAsync(Context.User.Id, CancellationToken.None);

            var now = DateTimeOffset.UtcNow;
            var blacklist = _blacklistService.GetActive(Context.User.Id, now);
            if (blacklist is not null)
            {
                track.Info(
                    "私信领取身份组被黑名单拦截: UserId={UserId}, ExpiresAt={ExpiresAt}",
                    Context.User.Id, blacklist.ExpiresAtUtc);
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(
                        BlacklistMessageFormatter.Format(blacklist, "领取「星辉」身份组"),
                        "### 无法领取身份组"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            var result = await _roleService.GrantInAllMemberGuildsAsync(Context.User.Id, CancellationToken.None);
            if (result.MemberGuildCount == 0)
            {
                track.Warning("私信领取身份组被拒绝: 用户不是已配置服务器成员, UserId={UserId}", Context.User.Id);
                await FollowupAsync(
                    components: MessagePrefab.AuthFail("你不是已配置服务器的成员，无法领取「星辉」身份组"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            if (result.Granted > 0)
            {
                if (result.Failed > 0)
                {
                    track.Warning(
                        "私信领取身份组部分失败: UserId={UserId}, Granted={Granted}, Failed={Failed}, Already={Already}, Errors={Errors}",
                        Context.User.Id, result.Granted, result.Failed, result.AlreadyHasRole, string.Join(" | ", result.Errors));
                    await FollowupAsync(
                        components: MessagePrefab.AnyNotifier(
                            $"已为你在 {result.Granted} 个服务器发放「星辉」身份组，但有 {result.Failed} 个服务器失败。",
                            "### 部分成功"),
                        allowedMentions: AllowedMentions.None,
                        ephemeral: true);
                    return;
                }

                track.Info("私信领取身份组成功: UserId={UserId}, Granted={Granted}, Already={Already}",
                    Context.User.Id, result.Granted, result.AlreadyHasRole);
                await FollowupAsync(
                    components: MessagePrefab.OperateSuccess("已为你发放「星辉」身份组。"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            if (result.AlreadyHasRole > 0 && result.Failed == 0)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyNotifier("你已经拥有「星辉」身份组。", "### 无需重复领取"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            track.Warning("私信领取身份组失败: UserId={UserId}, Failed={Failed}, Errors={Errors}",
                Context.User.Id, result.Failed, string.Join(" | ", result.Errors));
            await FollowupAsync(
                components: MessagePrefab.AnyFail("发放身份组失败，请稍后重试", "### 领取失败"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理私信领取身份组交互失败: UserId={UserId}", Context.User.Id);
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
            _logger.Warning(ex, "发送私信交互错误提示失败: UserId={UserId}", Context.User.Id);
        }
    }

    private async Task TryRespondErrorAsync()
    {
        try
        {
            if (Context.Interaction.HasResponded)
            {
                await FollowupAsync(
                    components: MessagePrefab.FunctionFail("处理交互时发生内部错误，请稍后重试"),
                    allowedMentions: AllowedMentions.None);
            }
            else
            {
                await RespondAsync(
                    components: MessagePrefab.FunctionFail("处理交互时发生内部错误，请稍后重试"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "发送私信交互错误提示失败: UserId={UserId}", Context.User.Id);
        }
    }
}
