using Discord;
using Discord.WebSocket;

namespace Lunarium.Bot.Lum.Component;

/// <summary>
/// 出入自动化消息卡片（Component V2）。
/// </summary>
public static class AutoWelcomeComponent
{
    private static readonly Color WelcomeColor = new(0x57F287);
    private static readonly Color LeaveColor = new(0xED4245);

    public static MessageComponent Welcome(SocketGuildUser user, string phrase)
    {
        var description = string.IsNullOrWhiteSpace(phrase)
            ? $"{user.Mention} 欢迎来到 **{user.Guild.Name}**！"
            : $"{user.Mention} 欢迎来到 **{user.Guild.Name}**！\n{phrase}";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(WelcomeColor);
            container.WithTextDisplay("## Welcome | 欢迎");
            container.WithSeparator();
            container.WithTextDisplay(description);
        }).Build();
    }

    public static MessageComponent Leave(SocketUser user)
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(LeaveColor);
            container.WithTextDisplay("## Leave | 离开");
            container.WithSeparator();
            container.WithTextDisplay($"{user.Mention} 离开了服务器... | Left the server...");
            container.WithSeparator();
            container.WithTextDisplay($"""
            - 用户名: {user.Username}
            - 数字ID: {user.Id}
            """);
        }).Build();
    }
}
