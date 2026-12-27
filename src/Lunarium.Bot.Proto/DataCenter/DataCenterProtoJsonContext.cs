using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lunarium.Bot.Proto.DataCenter;

/// <summary>
/// <c>Lunarium.Bot.Proto.DataCenter</c> 内部 HTTP 协议的源生成序列化上下文（AOT / 裁剪安全）。
/// </summary>
/// <remarks>
/// <see cref="JsonSourceGenerationOptionsAttribute"/> 没有 <c>Encoder</c> 参数，
/// 运行时请优先使用 <see cref="DataCenterProtoJson.Context"/> 以保持中文不转义与统一选项。
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(WorkUpdatedRequest))]
[JsonSerializable(typeof(WorkUpdatedResponse))]
public partial class DataCenterProtoJsonContext : JsonSerializerContext
{
}

/// <summary>DataCenter 内部 HTTP 协议的统一 JSON 序列化设置与上下文。</summary>
public static class DataCenterProtoJson
{
    /// <summary>紧凑、camelCase、大小写不敏感、忽略 null、ID 兼容字符串、中文不转义。</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>预配置的源生成序列化上下文（收发两端直接复用）。</summary>
    public static readonly DataCenterProtoJsonContext Context = new(Options);
}
