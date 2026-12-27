using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lunarium.Bot.Framework.LocalHttp;

/// <summary>框架自身输出及客户端解析错误响应使用的统一错误载荷。</summary>
internal readonly record struct LocalHttpErrorBody(string? Message);

/// <summary>
/// <see cref="LocalHttpErrorBody"/> 的源生成序列化上下文（AOT / 裁剪安全）。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(LocalHttpErrorBody))]
internal partial class LocalHttpErrorJsonContext : JsonSerializerContext
{
}

/// <summary>
/// <see cref="LocalHttpErrorBody"/> 的源生成序列化上下文（camelCase 输出，AOT / 裁剪安全）。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(LocalHttpErrorBody))]
internal partial class LocalHttpCamelCaseErrorJsonContext : JsonSerializerContext
{
}

/// <summary>错误载荷的统一 JSON 设置：紧凑输出、大小写不敏感、中文不转义。</summary>
internal static class LocalHttpErrorJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly LocalHttpErrorJsonContext Context = new(Options);

    public static readonly JsonSerializerOptions CamelCaseOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly LocalHttpCamelCaseErrorJsonContext CamelCaseContext = new(CamelCaseOptions);
}
