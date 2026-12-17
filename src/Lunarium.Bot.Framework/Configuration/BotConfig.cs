using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;

namespace Lunarium.Bot.Framework.Configuration;

/// <summary>
/// 各 Bot 根配置的公共基础设施视图（统一暴露部署者、健康监控与本机 RPC 配置节）。
/// </summary>
public interface IBotConfig
{
    DeployerConfig DeployerConfig { get; }
    HealthConfig HealthConfig { get; }
    RpcConfig RpcConfig { get; }
}

/// <summary>
/// 标准 Bot 根配置基类（对应 <c>appsettings.json</c>）：
/// 统一托管 <see cref="DeployerConfig"/>、<see cref="HealthConfig"/>、<see cref="RpcConfig"/> 与按服务器索引的 <see cref="GuildConfigs"/>。
/// <para>
/// 非 AI Bot 可直接 <c>public sealed class XxxConfig : BotConfig&lt;GuildConfig&gt;;</c>；
/// 需要额外顶层节（如 <c>AiConfig</c>）的 Bot 可在派生类添加属性并覆写 <see cref="ValidateAdditional"/>。
/// </para>
/// </summary>
/// <typeparam name="TGuildConfig">单服务器专属配置类型。</typeparam>
public abstract class BotConfig<TGuildConfig> : IBotConfig, IValidatableObject
    where TGuildConfig : class, IValidatableObject, new()
{
    /// <summary>全局部署者鉴权与运维通知配置。</summary>
    public DeployerConfig DeployerConfig { get; set; } = new();

    /// <summary>健康上报目标配置（指向 Monitor 服务端）。</summary>
    public HealthConfig HealthConfig { get; set; } = new();

    /// <summary>进程间本机 RPC 服务端与远端目标配置。</summary>
    public RpcConfig RpcConfig { get; set; } = new();

    /// <summary>按服务器 ID 索引的专属业务配置。</summary>
    public Dictionary<ulong, TGuildConfig> GuildConfigs { get; set; } = new();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var result in ConfigValidation.Check(DeployerConfig, nameof(DeployerConfig)))
        {
            yield return result;
        }

        foreach (var result in ConfigValidation.Check(HealthConfig, nameof(HealthConfig)))
        {
            yield return result;
        }

        foreach (var result in ConfigValidation.Check(RpcConfig, nameof(RpcConfig)))
        {
            yield return result;
        }

        if (GuildConfigs is null)
        {
            yield return new ValidationResult("不能为空", [nameof(GuildConfigs)]);
        }
        else
        {
            foreach (var (guildId, guildConfig) in GuildConfigs)
            {
                if (guildId == 0)
                {
                    yield return new ValidationResult("中存在为 0 的服务器ID", [nameof(GuildConfigs)]);
                }

                foreach (var result in ConfigValidation.Check(guildConfig, $"{nameof(GuildConfigs)}[{guildId}]"))
                {
                    yield return result;
                }
            }
        }

        foreach (var result in ValidateAdditional(validationContext))
        {
            yield return result;
        }
    }

    /// <summary>供派生类校验额外顶层配置节（例如 <c>AiConfig</c>）或跨节业务约束。</summary>
    protected virtual IEnumerable<ValidationResult> ValidateAdditional(ValidationContext validationContext) => [];
}
