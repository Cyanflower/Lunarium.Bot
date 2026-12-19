namespace Lunarium.Bot.AI;

/// <summary>
///     单次工具调用轨迹（供审计日志与排障展示）。
/// </summary>
public sealed record AiAgentToolTrace(
    int Turn,
    string ToolName,
    string CallId,
    string ArgumentsSummary,
    bool Succeeded,
    int OutputLength,
    TimeSpan Duration);

/// <summary>
///     多轮 Tool-Calling Agent 的最终结构化结果。
/// </summary>
/// <typeparam name="T">最终结构化输出类型。</typeparam>
public sealed record AiAgentResult<T>
{
    /// <summary>按目标 JSON Schema 反序列化后的最终结果。</summary>
    public required T Output { get; init; }

    /// <summary>模型最终输出的原始 JSON 文本。</summary>
    public required string RawText { get; init; }

    /// <summary>所有轮次累加的 token 用量。</summary>
    public required AiUsage TotalUsage { get; init; }

    /// <summary>实际发出的模型请求轮数（含强制收口轮与格式修复轮）。</summary>
    public required int TurnsUsed { get; init; }

    /// <summary>本次运行期间发生的工具调用轨迹。</summary>
    public required IReadOnlyList<AiAgentToolTrace> Traces { get; init; }

    /// <summary>实际使用的模型名。</summary>
    public required string Model { get; init; }

    /// <summary>总耗时。</summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>是否因达到 <see cref="AiAgentRequest.MaxTurns" /> 而触发了 <c>tool_choice=none</c> 强制收口。</summary>
    public bool ForcedFinalTurn { get; init; }

    /// <summary>因最终轮输出不符合 JSON Schema 而自动执行的格式修复轮数。</summary>
    public int FormatRepairTurnsUsed { get; init; }
}
