using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Lunarium.Bot.AI;

/// <summary>
///     供 <see cref="IAiAgentRunner" /> 调用的单个函数工具定义。
/// </summary>
public sealed class AiToolDefinition
{
    private AiToolDefinition(
        string name,
        string description,
        JsonElement parametersSchema,
        Func<JsonElement, CancellationToken, Task<string>> executeAsync)
    {
        Name = name;
        Description = description;
        ParametersSchema = parametersSchema;
        ExecuteAsync = executeAsync;
    }

    /// <summary>工具名称（匹配 <c>^[a-zA-Z0-9_-]{1,128}$</c>）。</summary>
    public string Name { get; }

    /// <summary>工具用途说明（给模型阅读）。</summary>
    public string Description { get; }

    /// <summary>参数 JSON Schema 对象。</summary>
    public JsonElement ParametersSchema { get; }

    /// <summary>实际执行委托：入参为模型生成的 JSON 对象，返回给模型的文本（推荐 JSON）。</summary>
    public Func<JsonElement, CancellationToken, Task<string>> ExecuteAsync { get; }

    /// <summary>
    ///     使用强类型参数和源生成 <see cref="JsonTypeInfo{T}" /> 创建工具定义。
    /// </summary>
    public static AiToolDefinition Create<TArgs>(
        string name,
        string description,
        JsonTypeInfo<TArgs> argsTypeInfo,
        Func<TArgs, CancellationToken, Task<string>> handler)
    {
        ValidateName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(argsTypeInfo);
        ArgumentNullException.ThrowIfNull(handler);

        var schemaNode = AiSchema.Export(argsTypeInfo);
        using var document = JsonDocument.Parse(schemaNode.ToJsonString());
        var schemaElement = document.RootElement.Clone();

        return new AiToolDefinition(
            name,
            description,
            schemaElement,
            async (rawArgs, ct) =>
            {
                TArgs? typed;
                try
                {
                    typed = JsonSerializer.Deserialize(rawArgs, argsTypeInfo);
                }
                catch (JsonException ex)
                {
                    throw new ArgumentException($"工具参数反序列化失败: {ex.Message}", ex);
                }

                if (typed is null)
                {
                    throw new ArgumentException("工具参数反序列化结果为 null。");
                }

                return await handler(typed, ct);
            });
    }

    /// <summary>
    ///     创建无参数工具定义。
    /// </summary>
    public static AiToolDefinition CreateParameterless(
        string name,
        string description,
        Func<CancellationToken, Task<string>> handler)
    {
        ValidateName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(handler);

        using var document = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""");
        var schemaElement = document.RootElement.Clone();

        return new AiToolDefinition(
            name,
            description,
            schemaElement,
            (_, ct) => handler(ct));
    }

    internal static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (name.Length > 128)
        {
            throw new ArgumentException("工具名称最长 128 个字符。", nameof(name));
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
            {
                throw new ArgumentException(
                    $"工具名称 '{name}' 只能包含 ASCII 字母、数字、下划线与连字符。", nameof(name));
            }
        }
    }
}
