using Discord;

namespace Lunarium.Bot.StarHopping.Component;

/// <summary>入口面板与私信入口消息的 Components V2 模板。</summary>
public static class EntryPanelComponent
{
    public const string ClaimRoleCustomId = "starhopping:claim_role";
    public const string LaunchInChannelCustomId = "starhopping:launch_in_channel";
    public const string RequestDmEntryCustomId = "starhopping:request_dm_entry";
    public const string LaunchInDmCustomId = "starhopping:launch_in_dm";

    public static MessageComponent Panel()
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(Color.Blue);
            container.WithTextDisplay("## ✨ 星图 · StarHopping");
            container.WithSeparator();
            container.WithTextDisplay("""
            欢迎来到星图社区。

            - 点击「领取『星辉』身份组」领取社区身份组
            - 点击「在本频道进入星图」直接在本频道启动星图 Activity
            - 点击「在 DM 进入星图」将入口发送到你的私信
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
                row.WithButton(
                    label: "在 DM 进入星图",
                    customId: RequestDmEntryCustomId,
                    style: ButtonStyle.Secondary,
                    emote: new Emoji("✉️"));
            });
        }).Build();
    }

    public static MessageComponent DmEntry()
    {
        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(Color.Blue);
            container.WithTextDisplay("## ✨ 星图 · StarHopping");
            container.WithSeparator();
            container.WithTextDisplay("点击下方按钮，在私信中进入星图。");
            container.WithSeparator();
            container.WithActionRow(row =>
            {
                row.WithButton(
                    label: "进入星图",
                    customId: LaunchInDmCustomId,
                    style: ButtonStyle.Primary,
                    emote: new Emoji("✨"));
            });
        }).Build();
    }
}
