using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;

namespace Lunarium.Bot.Template.Model;

/// <summary>
/// 完整配置（对应 <c>appsettings.json</c>）。
/// <para>
/// 公共节（<c>DeployerConfig</c> / <c>HealthConfig</c> / <c>RpcConfig</c> / <c>GuildConfigs</c>）继承自 <see cref="BotConfig{TGuildConfig}"/>。
/// 需要 AI 能力的 Bot 可添加 <c>public AiConfig AiConfig { get; set; } = new();</c> 并在 <c>ValidateAdditional</c> 中递归校验。
/// </para>
/// </summary>
public sealed class TemplateConfig : BotConfig<GuildConfig>;

/// <summary>
/// 单个服务器的专属配置。频道 / 身份组都归属唯一服务器，因此必须按服务器存放。
/// </summary>
public sealed class GuildConfig : IValidatableObject
{
    /// <summary>管理组身份组 ID（服务器作用域）。允许为空。</summary>
    public List<ulong> StaffIds { get; set; } = [];

    // 业务配置在此扩展，例如：
    // public MyFeatureConfig? MyFeature { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var result in ConfigValidation.CheckIdList(StaffIds, nameof(StaffIds)))
        {
            yield return result;
        }
    }
}
