using Discord;
using Discord.Interactions;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Moderation.InteractionSession;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.AppInteraction;

/// <summary>
/// <c>/维护</c> 运维命令：本服务器风控配置编辑（<c>GuildConfigs</c>）。
/// <para>
/// 按 <see cref="StaffGuard.ValidateConfigEditorAsync"/> 鉴权（已有配置受 <c>StaffCommandChannelId</c> 收窄，公开展示面板便于监督）；
/// 通用 LLM 运行配置与 API Key 维护由共享库 <c>Lunarium.Bot.AI.Interaction</c> 的 <c>/llm配置</c> 命令组统一提供。
/// </para>
/// </summary>
[Group("维护", "维护配置命令")]
public sealed class MaintainCommands : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly SessionManager _sessionManager;

    public MaintainCommands(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        SessionManager sessionManager)
    {
        _logger = logger.ForContext("AppInteraction.MaintainCommands");
        _configLoader = configLoader;
        _sessionManager = sessionManager;
    }

    /// <summary>打开本服务器风控配置编辑/预览面板（仅限修改当前服务器的 GuildConfigs）。</summary>
    [SlashCommand("编辑配置", "查看、添加或修改 Bot 在本服务器的风控配置")]
    public async Task EditConfigAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            var failure = await StaffGuard.ValidateConfigEditorAsync(Context, _configLoader);
            if (failure is not null)
            {
                track.Warning("编辑配置权限校验未通过: GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                    Context.Guild?.Id, Context.Channel?.Id, Context.User.Id);
                await RespondAsync(components: failure, ephemeral: true);
                return;
            }

            var guild = Context.Guild!;
            var isNew = !_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var existing);
            var allowModify = _configLoader.Value.DeployerConfig.AllowModifyByInteraction;
            var draft = isNew ? new GuildConfig() : existing!.GetDeepCopy();

            if (!allowModify)
            {
                track.Info("打开只读配置预览: GuildId={GuildId}, UserId={UserId}, IsNew={IsNew}",
                    guild.Id, Context.User.Id, isNew);

                var preview = ModerationConfigEditorSession.RenderReadOnlyPreview(
                    guild.Id,
                    guild.Name,
                    draft,
                    isNew);

                // 故意公开回复在频道内以便监督管理操作（遵循 project_style.md §4.4）；禁用提及避免刷屏。
                await RespondAsync(components: preview, allowedMentions: AllowedMentions.None);
                return;
            }

            var context = new ModerationConfigEditorContext(
                guild.Id,
                guild.Name,
                draft,
                isNew,
                AllowModify: true);

            var session = _sessionManager.Register<ModerationConfigEditorSession>(
                context,
                Context.User.Id.ToString());

            track.Info("配置编辑会话已创建: GuildId={GuildId}, UserId={UserId}, IsNew={IsNew}, SessionId={SessionId}",
                guild.Id, Context.User.Id, isNew, session.SessionId);

            await RespondAsync(components: session.Render(), allowedMentions: AllowedMentions.None);
        }
        catch (Exception ex)
        {
            track.Error(ex, "打开风控配置编辑面板异常: GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                Context.Guild?.Id, Context.Channel?.Id, Context.User.Id);
        }
    }
}
