using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.AuthRuleEngine;

namespace Lunarium.Bot.Framework.Configuration;

/// <summary>
/// 全局部署者与运维通知配置（各 Bot 共享，不区分服务器）。
/// <para>
/// <see cref="DeployerIds"/> 与 <see cref="PrimaryMaintainerId"/> 通过 <see cref="GetMaintainerIds"/>
/// 共同构成维护侧鉴权集合；<see cref="PrimaryMaintainerId"/> 额外作为重连/告警私信联系对象。
/// 两者均允许在本地开发时将 <see cref="PrimaryMaintainerId"/> 或 <see cref="LogChannelId"/> 置为 <c>0</c>（静默跳过通知）。
/// </para>
/// </summary>
public sealed class DeployerConfig : IValidatableObject
{
    /// <summary>部署者/维护者用户 ID 列表（允许为空，元素不得为 0）。</summary>
    public List<ulong> DeployerIds { get; set; } = [];

    /// <summary>主维护者用户 ID（纳入维护侧鉴权，并用于重连私信/@提及；0 表示不发送私信）。</summary>
    public ulong PrimaryMaintainerId { get; set; }

    /// <summary>全局运维/上线状态通知频道 ID（上线通知、运行期密钥入口卡片等；0 表示不发送）。</summary>
    public ulong LogChannelId { get; set; }

    /// <summary>
    /// 是否允许通过 Discord 交互（斜杠命令/按钮）修改业务配置并写回文件。
    /// <para>默认 <c>false</c>：配置以手工编辑为准。</para>
    /// </summary>
    public bool AllowModifyByInteraction { get; set; }

    /// <summary>返回合并后的完整维护者鉴权集合（<see cref="DeployerIds"/> + 非零 <see cref="PrimaryMaintainerId"/>）。</summary>
    public HashSet<ulong> GetMaintainerIds() => MaintainerIds.Build(DeployerIds, PrimaryMaintainerId);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var result in ConfigValidation.CheckIdList(DeployerIds, nameof(DeployerIds)))
        {
            yield return result;
        }
    }
}
