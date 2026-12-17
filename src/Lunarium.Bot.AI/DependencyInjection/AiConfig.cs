using System.ComponentModel.DataAnnotations;

namespace Lunarium.Bot.AI;

/// <summary>
///     面向配置文件（<c>appsettings.json</c> 的 <c>AiConfig</c> 节）的公共 AI 运行配置。
///     <para>
///         仅实现 .NET BCL 的 <see cref="IValidatableObject"/>，不依赖 Framework 或 Discord.Net；
///         可直接被 <c>ConfigLoader&lt;T&gt;</c> 加载校验，并通过
///         <see cref="ServiceCollectionExtensions.AddLunariumAi(Microsoft.Extensions.DependencyInjection.IServiceCollection, Lunarium.Common.Net.ProxyUrl?, Func{IServiceProvider, AiConfig})"/>
///         实现免重启热更新。
///     </para>
/// </summary>
public sealed class AiConfig : IValidatableObject
{
    public const int RequestTimeoutMinSeconds = 1;
    public const int RequestTimeoutMaxSeconds = 1800;
    public const int MaxRetriesMin = 0;
    public const int MaxRetriesMax = 10;

    /// <summary>是否启用 AI 功能总开关（默认开启）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>API 根地址（默认 DeepSeek 官方端点，可指向自建反向代理）。</summary>
    public string BaseUrl { get; set; } = "https://api.deepseek.com";

    /// <summary>默认模型名称。</summary>
    public string DefaultModel { get; set; } = "deepseek-flash";

    /// <summary>默认思考力度：<c>None</c> / <c>Low</c> / <c>High</c> / <c>Max</c>。</summary>
    public string ReasoningEffort { get; set; } = "Low";

    /// <summary>可选：存放 API Key 的密钥文件路径（优先于环境变量读取，绝不把密钥原文写入配置文件）。</summary>
    public string? ApiKeyFile { get; set; }

    /// <summary>可选：密钥文件未配置或缺失时回落的环境变量名（默认 <c>DEEPSEEK_API_KEY</c>）。</summary>
    public string ApiKeyEnvironmentVariable { get; set; } = "DEEPSEEK_API_KEY";

    /// <summary>单次 HTTP 尝试超时时间（秒，1–1800，默认 90）。</summary>
    public int RequestTimeoutSeconds { get; set; } = 90;

    /// <summary>传输层瞬时错误最大重试次数（0–10，默认 2）。</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>将 <see cref="ReasoningEffort"/> 解析为强类型枚举（非法值回落到 <see cref="AiReasoningEffort.Low"/>）。</summary>
    public AiReasoningEffort ParseReasoningEffort() =>
        Enum.TryParse<AiReasoningEffort>(ReasoningEffort, ignoreCase: true, out var parsed)
            ? parsed
            : AiReasoningEffort.Low;

    /// <summary>映射为底层 <see cref="AiOptions"/> 快照，供每次请求动态读取。</summary>
    public AiOptions ToAiOptions()
    {
        var resolvedUri = Uri.TryCreate(BaseUrl?.Trim(), UriKind.Absolute, out var uri)
            ? uri
            : new Uri("https://api.deepseek.com");

        return new AiOptions
        {
            BaseUrl = resolvedUri,
            ApiKey = null,
            ApiKeyFile = string.IsNullOrWhiteSpace(ApiKeyFile) ? null : ApiKeyFile.Trim(),
            ApiKeyEnvironmentVariable = string.IsNullOrWhiteSpace(ApiKeyEnvironmentVariable)
                ? "DEEPSEEK_API_KEY"
                : ApiKeyEnvironmentVariable.Trim(),
            DefaultModel = string.IsNullOrWhiteSpace(DefaultModel) ? "deepseek-flash" : DefaultModel.Trim(),
            RequestTimeout = TimeSpan.FromSeconds(Math.Clamp(RequestTimeoutSeconds, RequestTimeoutMinSeconds, RequestTimeoutMaxSeconds)),
            MaxRetries = Math.Clamp(MaxRetries, MaxRetriesMin, MaxRetriesMax),
        };
    }

    public AiConfig GetDeepCopy() => new()
    {
        Enabled = Enabled,
        BaseUrl = BaseUrl,
        DefaultModel = DefaultModel,
        ReasoningEffort = ReasoningEffort,
        ApiKeyFile = ApiKeyFile,
        ApiKeyEnvironmentVariable = ApiKeyEnvironmentVariable,
        RequestTimeoutSeconds = RequestTimeoutSeconds,
        MaxRetries = MaxRetries,
    };

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Uri.TryCreate(BaseUrl?.Trim(), UriKind.Absolute, out var uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            yield return new ValidationResult(
                $"必须是有效的 http/https 绝对地址，当前值为 '{BaseUrl}'",
                [nameof(BaseUrl)]);
        }

        if (string.IsNullOrWhiteSpace(DefaultModel))
        {
            yield return new ValidationResult("不能为空", [nameof(DefaultModel)]);
        }

        if (!Enum.TryParse<AiReasoningEffort>(ReasoningEffort, ignoreCase: true, out _))
        {
            yield return new ValidationResult(
                $"必须是 None / Low / High / Max 之一，当前值为 '{ReasoningEffort}'",
                [nameof(ReasoningEffort)]);
        }

        if (RequestTimeoutSeconds is < RequestTimeoutMinSeconds or > RequestTimeoutMaxSeconds)
        {
            yield return new ValidationResult(
                $"必须在 {RequestTimeoutMinSeconds} 到 {RequestTimeoutMaxSeconds} 之间，当前值为 {RequestTimeoutSeconds}",
                [nameof(RequestTimeoutSeconds)]);
        }

        if (MaxRetries is < MaxRetriesMin or > MaxRetriesMax)
        {
            yield return new ValidationResult(
                $"必须在 {MaxRetriesMin} 到 {MaxRetriesMax} 之间，当前值为 {MaxRetries}",
                [nameof(MaxRetries)]);
        }
    }
}
