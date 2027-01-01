using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.StarHopping.Component;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.AppInteraction;

/// <summary>私信中的星图入口命令。</summary>
[CommandContextType(InteractionContextType.BotDm)]
[IntegrationType(ApplicationIntegrationType.GuildInstall)]
public sealed class DmEntryModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly GuildMembershipService _membershipService;

    public DmEntryModule(ILogger logger, GuildMembershipService membershipService)
    {
        _logger = logger.ForContext("AppInteraction.DmEntryModule");
        _membershipService = membershipService;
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

            var memberGuildIds = await _membershipService.GetMemberGuildIdsAsync(Context.User.Id, CancellationToken.None);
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
