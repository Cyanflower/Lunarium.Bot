namespace Lunarium.Bot.AI;

/// <summary>当前生效 API Key 的来源（仅用于运维状态展示，绝不暴露密钥内容）。</summary>
public enum AiKeySource
{
    /// <summary>未配置任何可用密钥。</summary>
    None,

    /// <summary>通过 <see cref="AiOptions.ApiKey"/> 代码显式指定。</summary>
    ExplicitOption,

    /// <summary>通过 <see cref="IAiKeyConfigurator.SetApiKey"/> 在运行期进程内存中设置。</summary>
    Runtime,

    /// <summary>从 <see cref="AiOptions.ApiKeyFile"/> 密钥文件读取。</summary>
    SecretFile,

    /// <summary>从环境变量（如 <c>DEEPSEEK_API_KEY</c>）读取。</summary>
    EnvironmentVariable,
}

/// <summary>
///     解析当前可用的 API Key。
/// </summary>
/// <remarks>
///     每次调用都会重新解析，因此实现必须便宜且线程安全；
///     调用方（<see cref="IAiClient" />）在每次请求开始时读取一次并固定使用该值。
/// </remarks>
public interface IAiKeyProvider
{
    /// <summary>返回当前可用的 Key；未配置时返回 <see langword="null" />。</summary>
    string? GetApiKey();

    /// <summary>返回当前生效的 Key 来源（不含密钥原文）。</summary>
    AiKeySource GetActiveKeySource() => GetApiKey() is null ? AiKeySource.None : AiKeySource.ExplicitOption;
}
