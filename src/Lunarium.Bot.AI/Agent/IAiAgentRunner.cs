using System.Text.Json.Serialization.Metadata;

namespace Lunarium.Bot.AI;

/// <summary>
///     支持多轮工具调用、并以强类型结构化 JSON 收口的 AI Agent 运行器。
///     <para>
///         与单次无状态 <see cref="IAiClient" /> 职责分离；适用于需要自主查证上下文再做裁决的任务。
///     </para>
/// </summary>
public interface IAiAgentRunner
{
    /// <summary>是否已配置可用的 API Key。</summary>
    bool IsAvailable { get; }

    /// <summary>
    ///     运行多轮 Agent 循环，直至模型输出符合 <typeparamref name="T" /> 结构的最终结果或触达轮次上限收口。
    /// </summary>
    /// <exception cref="AiNotConfiguredException">未配置 API Key。</exception>
    /// <exception cref="AiInputTooLargeException">初始输入超过本地字符上限。</exception>
    /// <exception cref="AiException">请求、超时或响应格式失败。</exception>
    Task<AiAgentResult<T>> RunAsync<T>(
        AiAgentRequest request,
        JsonTypeInfo<T> outputTypeInfo,
        CancellationToken cancellationToken = default);
}
