using System.ComponentModel.DataAnnotations;

using Lunarium.Bot.Framework.Configuration;

namespace Lunarium.Bot.Lum.Model;

/// <summary>
/// Lum 机器人的完整配置（对应 <c>appsettings.json</c>）。
/// <para>
/// 公共节（<c>DeployerConfig</c> / <c>HealthConfig</c> / <c>RpcConfig</c> / <c>GuildConfigs</c>）继承自
/// <see cref="BotConfig{TGuildConfig}"/>；业务配置按服务器存放在 <see cref="GuildConfig"/>。
/// </para>
/// </summary>
public sealed class LumConfig : BotConfig<GuildConfig>;

/// <summary>
/// 单个服务器的专属配置。
/// <para>
/// channel / role 都必然归属唯一一个服务器，因此这类配置必须按服务器存放。
/// </para>
/// </summary>
public sealed class GuildConfig : IValidatableObject
{
    /// <summary>
    /// 管理组身份组ID（服务器作用域）。允许为空。
    /// </summary>
    public List<ulong> StaffIds { get; set; } = new();

    /// <summary>
    /// 出入自动化配置；为 <see langword="null"/> 表示该服务器不启用。
    /// </summary>
    public AutoWelcomeConfig? AutoWelcome { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var result in ConfigValidation.CheckIdList(StaffIds, nameof(StaffIds)))
        {
            yield return result;
        }

        if (AutoWelcome is not null)
        {
            foreach (var result in ConfigValidation.Check(AutoWelcome, nameof(AutoWelcome)))
            {
                yield return result;
            }
        }
    }
}

/// <summary>
/// 出入自动化（入群欢迎 / 自动分配身份组 / 离群通知）。
/// </summary>
public sealed class AutoWelcomeConfig
{
    /// <summary>欢迎消息发送的频道ID（必填）。</summary>
    [SnowflakeId]
    public ulong WelcomeChannelId { get; set; }

    /// <summary>入群时自动分配的身份组ID；为 <c>0</c> 表示不分配。</summary>
    public ulong AutoDistributeRoleId { get; set; }

    /// <summary>离群通知发送的频道ID；为 <c>0</c> 表示不通知。</summary>
    public ulong LeaveNotificationChannelId { get; set; }
}
