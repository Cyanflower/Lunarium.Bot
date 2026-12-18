using Discord;
using Discord.Interactions;

using Lunarium.Bot.Ticket.Model;

namespace Lunarium.Bot.Ticket.Component;

public static partial class ComponentTemplate
{
    /// <summary>工单频道创建时发送的开场消息（关闭后按钮会同步更新为禁用态）。</summary>
    public static class StartMessage
    {
        public const string ClosePrefix = "ticket:close";
        public const string ClosedPrefix = "ticket:closed";

        public static MessageComponent ToComponent(
            int ticketId,
            ulong ticketCreatorId,
            string content,
            bool isClosed = false)
        {
            return new ComponentBuilderV2().WithContainer(container =>
            {
                container.WithAccentColor(isClosed ? Color.LightGrey : Color.Blue);
                container.WithTextDisplay($"## 📋 社区服务中心 | {TicketData.FormatId(ticketId)}");
                container.WithSeparator();
                container.WithTextDisplay("""
                ### 👋 欢迎来到您的工单频道！
                """);
                container.WithSeparator();
                container.WithTextDisplay("""
                📌 **重要信息：**
                > - 这是一个私密频道，只有您和管理员可以看到
                > - 请详细描述您遇到的问题
                > - 管理员会尽快回复并处理您的诉求
                > - 在问题解决前，请保持耐心
                💬 **如何使用：**
                > - 您可以在此频道中与管理员自由交流
                > - 可以发送文字、图片和文件
                > - 如有更多问题，请随时补充说明
                🔒 **隐私保护：**
                > - 您的诉求内容会严格保密
                > - 仅授权的管理员可以查看
                > - 处理完成后会进行归档保存
                """);
                container.WithSeparator();
                container.WithTextDisplay($"""
                ### 📝 工单内容：
                {content}
                """);
                container.WithSeparator();
                container.WithTextDisplay($"""
                提交人：<@{ticketCreatorId}>
                -# 以下按钮仅管理组可操作
                """);
                container.WithActionRow(row =>
                {
                    if (isClosed)
                    {
                        row.WithButton(
                            label: "工单已关闭",
                            customId: $"{ClosedPrefix}:{ticketId}",
                            style: ButtonStyle.Secondary,
                            emote: new Emoji("🔒"),
                            disabled: true);
                    }
                    else
                    {
                        row.WithButton(
                            label: "关闭工单",
                            customId: $"{ClosePrefix}:{ticketId}",
                            style: ButtonStyle.Danger,
                            emote: new Emoji("🔒"));
                    }
                });
            })
            .Build();
        }
    }

    /// <summary>关闭工单的二次确认模态窗（customId 带工单号，关闭说明可选）。</summary>
    public static class CloseModal
    {
        /// <summary>模态窗 customId 前缀；实际 ID 为 <c>modal:ticket:close:{ticketId}</c>。</summary>
        public const string ModalCustomIdPrefix = "modal:ticket:close";

        public static Modal ToModal(int ticketId)
        {
            return new ModalBuilder()
                .WithTitle($"关闭 {TicketData.FormatId(ticketId)}")
                .WithCustomId($"{ModalCustomIdPrefix}:{ticketId}")
                .AddTextInput(
                    label: "关闭说明（可选）",
                    customId: "reason",
                    placeholder: "留空则直接关闭；填写后将记录在频道关闭通告内",
                    style: TextInputStyle.Paragraph,
                    maxLength: 1000,
                    required: false)
                .Build();
        }

        public sealed class InteractionModal : IModal
        {
            public string Title => "关闭工单";

            [ModalTextInput("reason")]
            [RequiredInput(false)]
            public string Reason { get; set; } = string.Empty;
        }
    }

    /// <summary>关闭工单通告上的归档按钮：删除频道 / 保留频道。</summary>
    public static class CloseNotice
    {
        public const string ArchiveDeletePrefix = "close:archive:delete";
        public const string ArchiveKeepPrefix = "close:archive:keep";

        /// <summary>可点击的归档选项：删除频道（危险）/ 保留频道（中性）。</summary>
        public static MessageComponent ToArchiveComponents(int ticketId) => new ComponentBuilder()
            .WithButton(
                label: "归档并删除频道",
                customId: $"{ArchiveDeletePrefix}:{ticketId}",
                style: ButtonStyle.Danger)
            .WithButton(
                label: "归档并保留频道",
                customId: $"{ArchiveKeepPrefix}:{ticketId}",
                style: ButtonStyle.Secondary)
            .Build();

        /// <summary>
        /// 归档完成后的禁用态，保留操作痕迹。
        /// <paramref name="deleteChannel"/> 为 <see langword="null"/> 时表示归档方式未知（例如已被斜杠命令归档）。
        /// </summary>
        public static MessageComponent ToArchivedComponents(int ticketId, bool? deleteChannel = null)
        {
            var label = deleteChannel switch
            {
                true => "已归档 · 频道将删除",
                false => "已归档 · 频道已保留",
                null => "已归档",
            };

            return new ComponentBuilder()
                .WithButton(
                    label: label,
                    customId: $"close:archived:{ticketId}",
                    style: ButtonStyle.Secondary,
                    disabled: true)
                .Build();
        }
    }
}
