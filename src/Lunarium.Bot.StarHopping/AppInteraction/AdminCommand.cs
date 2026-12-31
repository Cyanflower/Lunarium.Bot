using System.Text;

using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.StarHopping.Model;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.AppInteraction;

/// <summary>维护组管理命令：发布入口面板。</summary>
[Group("管理", "管理命令")]
public sealed class AdminCommand : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly PanelService _panelService;

    public AdminCommand(
        ILogger logger,
        ConfigLoader<StarHoppingConfig> configLoader,
        PanelService panelService)
    {
        _logger = logger.ForContext("AppInteraction.AdminCommand");
        _configLoader = configLoader;
        _panelService = panelService;
    }

    [SlashCommand("发布入口面板", "将星图入口面板发布或更新到本服务器配置的入口面板频道")]
    public async Task PublishEntryPanelAsync()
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

            if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var config))
            {
                await FollowupAsync(components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"), ephemeral: true);
                return;
            }

            var failure = await ValidateAdminAsync(config);
            if (failure is not null)
            {
                track.Warning("管理命令鉴权失败: Command=发布入口面板, GuildId={GuildId}, UserId={UserId}",
                    guild.Id, Context.User.Id);
                await FollowupAsync(components: failure, ephemeral: true);
                return;
            }

            var result = await _panelService.PublishAsync(guild, Context.User.Id, CancellationToken.None);
            if (!result.Success || result.Message is null)
            {
                track.Warning("发布入口面板失败: GuildId={GuildId}, Error={Error}",
                    guild.Id, result.Error);
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(result.Error ?? "发布入口面板失败", "### 发布失败"),
                    ephemeral: true);
                return;
            }

            var summary = new StringBuilder();
            summary.AppendLine(result.Updated
                ? $"入口面板已原地更新: {result.Message.GetJumpUrl()}"
                : $"入口面板已发布: {result.Message.GetJumpUrl()}");
            if (!string.IsNullOrWhiteSpace(result.Warning))
            {
                summary.AppendLine($"⚠️ {result.Warning}");
            }

            track.Info("入口面板已发布: GuildId={GuildId}, ChannelId={ChannelId}, MessageId={MessageId}, Updated={Updated}, OperatorId={OperatorId}",
                guild.Id, result.Message.Channel.Id, result.Message.Id, result.Updated, Context.User.Id);

            await FollowupAsync(
                components: MessagePrefab.OperateSuccess(summary.ToString()),
                ephemeral: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "执行发布入口面板命令失败: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
            await TryFollowupErrorAsync();
        }
    }

    private Task<MessageComponent?> ValidateAdminAsync(GuildConfig config)
    {
        var maintainerIds = _configLoader.Value.DeployerConfig.GetMaintainerIds();
        return RuleEngine.ValidateAsync(
            Context,
            new BaseRuleSet.MaintainerBypass(maintainerIds),
            new BaseRuleSet.RequireAdminRole(config.StaffRoleIds.ToHashSet()));
    }

    private async Task TryFollowupErrorAsync()
    {
        try
        {
            await FollowupAsync(
                components: MessagePrefab.FunctionFail("执行命令时发生内部错误，请稍后重试"),
                ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "发送管理命令错误提示失败: UserId={UserId}", Context.User.Id);
        }
    }
}
