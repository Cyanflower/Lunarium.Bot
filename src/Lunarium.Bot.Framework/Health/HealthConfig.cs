using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Logging;

namespace Lunarium.Bot.Framework.Health;

/// <summary>
/// 统一健康上报目标配置（指向 <c>Lunarium.Bot.HealthMonitor</c> 服务端地址与端口，各 Bot 共享）。
/// <para>
/// 本配置嵌入各 Bot 主配置文件的 <c>HealthConfig</c> 节；Monitor 自身监听端口由 Monitor 独立配置。
/// 既有字段 <see cref="Enabled"/>、<see cref="Host"/>、<see cref="Port"/> 严禁改名，以兼容存量 <c>appsettings.json</c>。
/// </para>
/// </summary>
public sealed class HealthConfig : IValidatableObject
{
    /// <summary>端口下界（含）。</summary>
    public const int PortInclusiveMin = 1024;

    /// <summary>端口上界（含）。</summary>
    public const int PortInclusiveMax = 65535;

    /// <summary>默认回落的内部鉴权 Token 环境变量名。</summary>
    public const string DefaultAuthTokenEnvVar = "HEALTH_MONITOR_RPC_TOKEN";

    /// <summary>是否启用向 Monitor 服务端上报健康状态（默认关闭）。</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Monitor 服务端环回主机名或 IP 地址（默认 <c>127.0.0.1</c>）。</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>Monitor 服务端端口（默认 <c>52000</c>）。</summary>
    public int Port { get; set; } = 52000;

    /// <summary>内部鉴权 Token 密钥文件路径（可选；同机各 Bot 可共用只读 <c>0600</c> 文件）。</summary>
    public string? AuthTokenFile { get; set; }

    /// <summary>密钥文件缺失时回落的环境变量名（缺省回落 <see cref="DefaultAuthTokenEnvVar"/>）。</summary>
    public string? AuthTokenEnvVar { get; set; }

    /// <summary>逻辑 Bot 身份 ID；为空时自动取入口程序集名称（如 <c>Lunarium.Bot.Ticket</c>）。</summary>
    public string? BotId { get; set; }

    /// <summary>systemd unit 名；为空时在 Linux 上尝试从 <c>/proc/self/cgroup</c> 自动提取。</summary>
    public string? SystemdUnit { get; set; }

    /// <summary>Monitor 不可用或未启用时的本地回退 / 直连告警配置（可选，缺省使用默认值）。</summary>
    public HealthFallbackConfig Fallback { get; set; } = new();

    /// <summary>拼装供 <see cref="LocalHttpClient"/> 使用的基准绝对 HTTP URI。</summary>
    public Uri BuildBaseAddress()
    {
        var normalizedHost = Host.Trim();
        if (normalizedHost.Length >= 2 && normalizedHost[0] == '[' && normalizedHost[^1] == ']')
        {
            normalizedHost = normalizedHost[1..^1];
        }

        return new UriBuilder(Uri.UriSchemeHttp, normalizedHost, Port).Uri;
    }

    /// <summary>按「<see cref="AuthTokenFile"/> → <see cref="AuthTokenEnvVar"/> / 默认环境变量」顺序解析内部鉴权 Token。</summary>
    public string? ResolveAuthToken(ILogger? logger = null, string? fallbackEnvVar = null)
    {
        var envVar = !string.IsNullOrWhiteSpace(AuthTokenEnvVar)
            ? AuthTokenEnvVar
            : (!string.IsNullOrWhiteSpace(fallbackEnvVar) ? fallbackEnvVar : DefaultAuthTokenEnvVar);

        return SecretFileReader.ReadSecret(
            AuthTokenFile,
            envVar,
            logger,
            "HealthConfig.AuthTokenFile");
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var result in ConfigValidation.Check(Fallback, nameof(Fallback)))
        {
            yield return result;
        }

        if (!Enabled)
        {
            yield break;
        }

        if (!RpcConfig.IsLoopbackHost(Host))
        {
            yield return new ValidationResult(
                $"必须是环回地址（如 127.0.0.1 / ::1 / localhost），当前值为 '{Host}'",
                [nameof(Host)]);
        }

        if (Port is < PortInclusiveMin or > PortInclusiveMax)
        {
            yield return new ValidationResult(
                $"必须在 {PortInclusiveMin} 到 {PortInclusiveMax} 之间，当前值为 {Port}",
                [nameof(Port)]);
        }

        if (!string.IsNullOrWhiteSpace(SystemdUnit)
            && !LinuxCgroupProbe.IsValidSystemdUnit(SystemdUnit.Trim()))
        {
            yield return new ValidationResult(
                $"必须是合法的应用级 systemd .service 名称，当前值为 '{SystemdUnit}'",
                [nameof(SystemdUnit)]);
        }
    }
}
