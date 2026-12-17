using System.ComponentModel.DataAnnotations;
using System.Net;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Logging;

namespace Lunarium.Bot.Framework.LocalHttp;

/// <summary>
/// 进程间本机 HTTP RPC 统一配置（含本进程服务端 <see cref="Local"/> 与调用目标表 <see cref="Remote"/>）。
/// </summary>
public sealed class RpcConfig : IValidatableObject
{
    /// <summary>本进程作为本机 RPC 服务端的监听配置（可选；不提供服务时可设为 <see langword="null"/> 或 <c>Enabled = false</c>）。</summary>
    public LocalRpcServerConfig? Local { get; set; }

    /// <summary>本进程调用的其他本机 RPC 服务目标，键为逻辑服务名（如 <c>Archive</c>）。</summary>
    public Dictionary<string, RemoteRpcTargetConfig> Remote { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按服务名（忽略大小写）查找远端 RPC 目标配置。</summary>
    public bool TryGetRemote(string serviceName, out RemoteRpcTargetConfig target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        if (Remote is not null)
        {
            if (Remote.TryGetValue(serviceName, out target!))
            {
                return true;
            }

            foreach (var (key, value) in Remote)
            {
                if (string.Equals(key, serviceName, StringComparison.OrdinalIgnoreCase))
                {
                    target = value;
                    return true;
                }
            }
        }

        target = null!;
        return false;
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Local is not null)
        {
            foreach (var result in ConfigValidation.Check(Local, nameof(Local)))
            {
                yield return result;
            }
        }

        if (Remote is null)
        {
            yield return new ValidationResult("不能为 null", [nameof(Remote)]);
            yield break;
        }

        foreach (var (name, target) in Remote)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                yield return new ValidationResult("中存在空白服务名", [nameof(Remote)]);
            }

            foreach (var result in ConfigValidation.Check(target, $"{nameof(Remote)}[{name}]"))
            {
                yield return result;
            }
        }
    }

    internal static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var trimmed = host.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(trimmed, out var ip) && IPAddress.IsLoopback(ip);
    }
}

/// <summary>本进程作为本机 RPC 服务端的监听与鉴权配置。</summary>
public sealed class LocalRpcServerConfig : IValidatableObject
{
    public const int PortInclusiveMin = 1024;
    public const int PortInclusiveMax = 65535;

    /// <summary>是否启动本机 RPC 服务端（默认关闭）。</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>监听主机（必须为环回地址，默认 <c>127.0.0.1</c>）。</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>监听端口（默认 <c>52001</c>）。</summary>
    public int Port { get; set; } = 52001;

    /// <summary>内部鉴权 Token 密钥文件路径（优先读取，不写死在配置文件中）。</summary>
    public string? AuthTokenFile { get; set; }

    /// <summary>可选：密钥文件缺失时回落的环境变量名。</summary>
    public string? AuthTokenEnvVar { get; set; }

    /// <summary>按「<see cref="AuthTokenFile"/> → 环境变量」顺序解析内部鉴权 Token。</summary>
    public string? ResolveAuthToken(ILogger? logger = null, string? fallbackEnvVar = null) =>
        SecretFileReader.ReadSecret(
            AuthTokenFile,
            string.IsNullOrWhiteSpace(AuthTokenEnvVar) ? fallbackEnvVar : AuthTokenEnvVar,
            logger,
            "RpcConfig.Local.AuthTokenFile");

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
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
    }
}

/// <summary>本机环回 RPC 远端调用目标配置。</summary>
public sealed class RemoteRpcTargetConfig : IValidatableObject
{
    public const int PortInclusiveMin = 1024;
    public const int PortInclusiveMax = 65535;
    public const int TimeoutMinSeconds = 1;
    public const int TimeoutMaxSeconds = 300;

    /// <summary>协议方案（<c>http</c> 或 <c>https</c>，默认 <c>http</c>）。</summary>
    public string Scheme { get; set; } = "http";

    /// <summary>目标主机（必须为环回地址，防止内部 Token 泄露到外部网络）。</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>目标端口（1024–65535）。</summary>
    public int Port { get; set; } = 52001;

    /// <summary>单次 RPC 请求超时时间（秒，1–300，默认 30）。</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>内部鉴权 Token 密钥文件路径（优先读取）。</summary>
    public string? AuthTokenFile { get; set; }

    /// <summary>可选：密钥文件缺失时回落的环境变量名。</summary>
    public string? AuthTokenEnvVar { get; set; }

    /// <summary>拼装供 <see cref="LocalHttpClient"/> 使用的基准绝对 URI。</summary>
    public Uri BuildBaseAddress()
    {
        var normalizedHost = Host.Trim();
        if (normalizedHost.Length >= 2 && normalizedHost[0] == '[' && normalizedHost[^1] == ']')
        {
            normalizedHost = normalizedHost[1..^1];
        }

        return new UriBuilder(Scheme.Trim(), normalizedHost, Port).Uri;
    }

    /// <summary>按「<see cref="AuthTokenFile"/> → 环境变量」顺序解析内部鉴权 Token。</summary>
    public string? ResolveAuthToken(ILogger? logger = null, string? fallbackEnvVar = null) =>
        SecretFileReader.ReadSecret(
            AuthTokenFile,
            string.IsNullOrWhiteSpace(AuthTokenEnvVar) ? fallbackEnvVar : AuthTokenEnvVar,
            logger,
            $"RpcConfig.Remote({Host}:{Port})");

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.Equals(Scheme?.Trim(), Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Scheme?.Trim(), Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            yield return new ValidationResult(
                $"必须是 http 或 https，当前值为 '{Scheme}'",
                [nameof(Scheme)]);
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

        if (TimeoutSeconds is < TimeoutMinSeconds or > TimeoutMaxSeconds)
        {
            yield return new ValidationResult(
                $"必须在 {TimeoutMinSeconds} 到 {TimeoutMaxSeconds} 之间，当前值为 {TimeoutSeconds}",
                [nameof(TimeoutSeconds)]);
        }
    }
}
