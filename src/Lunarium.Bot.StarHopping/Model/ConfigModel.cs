using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;

namespace Lunarium.Bot.StarHopping.Model;

/// <summary>
/// 星图入口机器人的完整配置（对应 <c>appsettings.json</c>）。
/// <para>
/// 公共节（<c>DeployerConfig</c> / <c>HealthConfig</c> / <c>RpcConfig</c> / <c>GuildConfigs</c>）继承自
/// <see cref="BotConfig{TGuildConfig}"/>。
/// </para>
/// </summary>
public sealed class StarHoppingConfig : BotConfig<GuildConfig>;

/// <summary>
/// 单个服务器的专属配置。
/// </summary>
public sealed class GuildConfig : IValidatableObject
{
    /// <summary>入口面板所在频道 ID；同时作为自动删除监控频道。</summary>
    [SnowflakeId]
    public ulong EntryPanelChannel { get; set; }

    /// <summary>可由入口面板领取的「星辉」身份组 ID。</summary>
    [SnowflakeId]
    public ulong StarLightRoleId { get; set; }

    /// <summary>自动删除消息豁免的身份组 ID 列表（维护组用户 ID 另行从 DeployerConfig 解析）。</summary>
    public List<ulong> StaffRoleIds { get; set; } = [];

    /// <summary>入口面板消息 ID（由 Bot 发布面板后回写；非 0 时再次发布将原地更新）。</summary>
    public ulong EntryPanelMessageId { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (StaffRoleIds is null)
        {
            yield return new ValidationResult("不能为 null", [nameof(StaffRoleIds)]);
            yield break;
        }

        foreach (var result in ConfigValidation.CheckIdList(StaffRoleIds, nameof(StaffRoleIds)))
        {
            yield return result;
        }
    }
}
