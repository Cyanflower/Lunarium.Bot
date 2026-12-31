using Discord;
using Discord.API;
using Discord.WebSocket;

namespace Lunarium.Bot.Framework.Interaction;

/// <summary>
/// 直接向 Discord 交互回调端点返回 <c>LAUNCH_ACTIVITY</c>（type 12），拉起当前应用的 Activity。
/// <para>
/// 当前 vendored Discord.Net 3.20.2 的 <see cref="InteractionResponseType"/> 尚未包含 <c>LaunchActivity = 12</c>，
/// 因此复用 Discord.Net 内部 REST 客户端发送原始回调；调用方必须在收到交互后 3 秒内直接调用，
/// 不能先 defer。
/// </para>
/// </summary>
public static class DiscordActivityLauncher
{
    /// <summary>Discord InteractionCallbackType.LAUNCH_ACTIVITY。</summary>
    public const int LaunchActivityResponseType = 12;

    public static Task LaunchActivityAsync(this SocketInteraction interaction, RequestOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(interaction);

        var response = new InteractionResponse
        {
            Type = (InteractionResponseType)LaunchActivityResponseType,
        };

        return interaction.Discord.ApiClient.CreateInteractionResponseAsync(
            response,
            interaction.Id,
            interaction.Token,
            options);
    }
}
