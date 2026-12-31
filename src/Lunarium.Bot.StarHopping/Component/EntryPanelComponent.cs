using Discord;

namespace Lunarium.Bot.StarHopping.Component;

/// <summary>入口面板的 Components V2 模板。</summary>
public static class EntryPanelComponent
{
    public const string LaunchInChannelCustomId = "starhopping:launch_in_channel";
    public const string DmLaunchCustomId = "starhopping:dm_launch";

    public static MessageComponent Panel()
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(Color.Blue);
            container.WithTextDisplay("## ✨ 星图 · StarHopping");
            container.WithSeparator();
            container.WithTextDisplay("""
            欢迎使用 星图 2.0 · StarHopping。

            - 点击「在本频道进入星图」直接在本频道启动星图 Activity
            > 星图 Activity 没有使用任何 Discord Activity 共享 API，每人的 Activity 内容仅自己可见
            > 若想让自己不显示在活动列表处，可在添加 APP 后，使用 Discord APP 面板**或**在与 Bot 的私信中使用`/星图`命令，可在与 Bot 的私信中启动星图 Activity
            """);
            container.WithSeparator();
            container.WithTextDisplay("-# 本频道仅保留入口面板，其他消息会被自动清理。");
            container.WithSeparator();
            container.WithActionRow(row =>
            {
                row.WithButton(
                    label: "在本频道进入星图",
                    customId: LaunchInChannelCustomId,
                    style: ButtonStyle.Primary,
                    emote: new Emoji("✨"));
            });
        }).Build();
    }

    /// <summary>私信入口面板（通过 /星图 命令发送）。</summary>
    public static MessageComponent DmPanel()
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(Color.Blue);
            container.WithTextDisplay("## ✨ 星图 · StarHopping");
            container.WithSeparator();
            container.WithTextDisplay("""
            欢迎使用 星图 2.0 · StarHopping。

            - 点击「进入星图」直接启动星图 Activity
            > 星图 Activity 没有使用任何 Discord Activity 共享 API，每人的 Activity 内容仅自己可见
            """);
            container.WithSeparator();
            container.WithActionRow(row =>
            {
                row.WithButton(
                    label: "进入星图",
                    customId: DmLaunchCustomId,
                    style: ButtonStyle.Primary,
                    emote: new Emoji("✨"));
            });
        }).Build();
    }
}
