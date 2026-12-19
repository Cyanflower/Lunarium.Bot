namespace Lunarium.Bot.AI;

/// <summary>
///     多轮 Tool-Calling Agent 推理请求。
/// </summary>
public sealed record AiAgentRequest
{
    /// <summary>
    ///     恒定系统指令（顶层 <c>instructions</c>）。请不要把每次变化的业务数据拼入这里，以保持前缀缓存命中。
    /// </summary>
    public required string Instructions { get; init; }

    /// <summary>初始用户输入。</summary>
    public required string Input { get; init; }

    /// <summary>允许模型调用的工具列表（名称必须唯一）。</summary>
    public IReadOnlyList<AiToolDefinition> Tools { get; init; } = [];

    /// <summary>模型 id。为 <c>null</c> 时使用 <see cref="AiOptions.DefaultModel" />。</summary>
    public string? Model { get; init; }

    /// <summary>思考力度，默认 <see cref="AiReasoningEffort.Low" />。</summary>
    public AiReasoningEffort Effort { get; init; } = AiReasoningEffort.Low;

    /// <summary>允许模型调用工具的最大轮次（达到上限后将追加一次 <c>tool_choice=none</c> 强制收口）。</summary>
    public int MaxTurns { get; init; } = 6;

    /// <summary>整个 Agent 多轮执行的总超时时间。</summary>
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>单次工具返回文本的字符上限，超出将被截断。</summary>
    public int MaxToolOutputChars { get; init; } = 12_000;

    /// <summary>单轮输出 token 上限。</summary>
    public int? MaxOutputTokens { get; init; } = 2048;

    /// <summary>
    ///     最终轮输出在 <c>status=completed</c> 下无法解析为合法结构化 JSON 时的最大自动修复轮数（0~3，默认 1；设为 0 关闭）。
    ///     <para>修复轮使用 <c>tool_choice=none</c> 并保留前序上下文，仅要求模型按目标 Schema 重新输出纯 JSON。</para>
    /// </summary>
    public int MaxFormatRepairAttempts { get; init; } = 1;

    /// <summary>采样温度（仅非思考模式下生效）。</summary>
    public double? Temperature { get; init; }
}
