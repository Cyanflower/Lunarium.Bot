using Discord;

namespace Lunarium.Bot.StarHopping.Component;

/// <summary>入口面板的 Components V2 模板。</summary>
public static class EntryPanelComponent
{
    public const string ClaimRoleCustomId = "starhopping:claim_role";
    public const string LaunchInChannelCustomId = "starhopping:launch_in_channel";
    public const string DmClaimRoleCustomId = "starhopping:dm_claim_role";
    public const string DmLaunchCustomId = "starhopping:dm_launch";

    public static MessageComponent Panel()
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(Color.Blue);
            container.WithTextDisplay("## ✨ 星图 · StarHopping");
            container.WithSeparator();
            container.WithTextDisplay("""
            欢迎使用星图 2.0 · StarHopping。

            - 点击「领取『星辉』身份组」领取社区身份组
            - 点击「在本频道进入星图」直接在本频道启动星图 Activity
            > 在添加 APP 后，使用 Discord APP 面板或在与 Bot 的私信中使用`/星图`命令，可在私信处启动星图 Activity
            """);
            container.WithSeparator();
            container.WithTextDisplay("-# 本频道仅保留入口面板，其他消息会被自动清理。");
            container.WithSeparator();
            container.WithActionRow(row =>
            {
                row.WithButton(
                    label: "领取「星辉」身份组",
                    customId: ClaimRoleCustomId,
                    style: ButtonStyle.Success,
                    emote: new Emoji("🌟"));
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
            欢迎来到星图社区。

            - 点击「领取『星辉』身份组」领取社区身份组
            - 点击「进入星图」直接启动星图 Activity
            """);
            container.WithSeparator();
            container.WithActionRow(row =>
            {
                row.WithButton(
                    label: "领取「星辉」身份组",
                    customId: DmClaimRoleCustomId,
                    style: ButtonStyle.Success,
                    emote: new Emoji("🌟"));
                row.WithButton(
                    label: "进入星图",
                    customId: DmLaunchCustomId,
                    style: ButtonStyle.Primary,
                    emote: new Emoji("✨"));
            });
        }).Build();
    }
}
