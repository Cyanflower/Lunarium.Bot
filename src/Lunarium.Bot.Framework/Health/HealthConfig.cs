using System.ComponentModel.DataAnnotations;

namespace Lunarium.Bot.Framework.Health;

/// <summary>
/// 统一健康上报目标配置（指向 <c>Lunarium.Bot.HealthMonitor</c> 服务端地址与端口，各 Bot 共享）。
/// <para>
/// 本配置嵌入各 Bot 主配置文件的 <c>HealthConfig</c> 节；Monitor 自身监听端口由 Monitor 独立配置。
/// </para>
/// </summary>
public sealed class HealthConfig : IValidatableObject
{
    /// <summary>端口下界（含）。</summary>
    public const int PortInclusiveMin = 1024;

    /// <summary>端口上界（含）。</summary>
    public const int PortInclusiveMax = 65535;

    /// <summary>是否启用向 Monitor 服务端上报健康状态（默认关闭）。</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Monitor 服务端主机名或 IP 地址（默认 <c>127.0.0.1</c>）。</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>Monitor 服务端端口（默认 <c>52000</c>）。</summary>
    public int Port { get; set; } = 52000;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host.Trim()) == UriHostNameType.Unknown)
        {
            yield return new ValidationResult(
                $"必须是有效的主机名或 IP 地址，当前值为 '{Host}'",
                [nameof(Host)]);
        }

        if (Port is < PortInclusiveMin or > PortInclusiveMax)
        {
            yield return new ValidationResult(
                $"必须在 {PortInclusiveMin} 到 {PortInclusiveMax} 之间，当前值为 {Port}",
                [nameof(Port)]);
        }
    }
}
