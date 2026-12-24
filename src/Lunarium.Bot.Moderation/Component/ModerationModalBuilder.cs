using System.Globalization;
using Discord;
using Discord.Interactions;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Component;

/// <summary>审单卡片「⚙️ 自定义 / 跳级」弹窗构造器与绑定模型。</summary>
public static class ModerationModalBuilder
{
    public static Modal BuildCustomExecutionModal(ModerationCase modCase, int recommendedTier)
    {
        var customId = CustomId.CreateIdString(
            ModerationCardBuilder.Scope,
            ModerationCardBuilder.ActionCustomSubmit,
            modCase.CaseId.ToString(CultureInfo.InvariantCulture));

        return new ModalBuilder()
            .WithTitle($"自定义/跳级执行 {modCase}")
            .WithCustomId(customId)
            .AddTextInput(
                label: $"处罚档位（1~{PunishmentTierTable.MaxTier}，跳级直接填目标档位）",
                customId: "tier",
                style: TextInputStyle.Short,
                placeholder: $"1 到 {PunishmentTierTable.MaxTier} 的整数",
                minLength: 1,
                maxLength: 1,
                required: true,
                value: Math.Clamp(recommendedTier, 1, PunishmentTierTable.MaxTier).ToString(CultureInfo.InvariantCulture))
            .AddTextInput(
                label: "自定义处罚原因（留空沿用规则与 AI 摘要）",
                customId: "reason",
                style: TextInputStyle.Paragraph,
                placeholder: "例如：反规避刻意卡字数恶意顶帖，直接跳级处理",
                minLength: 0,
                maxLength: 200,
                required: false)
            .AddTextInput(
                label: "覆盖禁言时长（留空按档位；0=不禁言）",
                customId: "timeout",
                style: TextInputStyle.Short,
                placeholder: "如：30m、12h、3d、0（最长 28d）",
                minLength: 0,
                maxLength: 20,
                required: false)
            .AddTextInput(
                label: "覆盖涉事帖处理（留空按默认；不处理/优先归档/锁帖）",
                customId: "thread_action",
                style: TextInputStyle.Short,
                placeholder: "如：不处理、优先归档 7d、优先归档 永久、锁帖 72h",
                minLength: 0,
                maxLength: 30,
                required: false)
            .Build();
    }

    public sealed class CustomExecutionModal : IModal
    {
        public string Title => "自定义/跳级执行";

        [ModalTextInput("tier")]
        public string Tier { get; set; } = string.Empty;

        [ModalTextInput("reason")]
        public string? Reason { get; set; }

        [ModalTextInput("timeout")]
        public string? Timeout { get; set; }

        [ModalTextInput("thread_action")]
        public string? ThreadAction { get; set; }
    }
}
