using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lunarium.Bot.Proto.Health;

/// <summary>
/// <c>Lunarium.Bot.Proto.Health</c> 内部 HTTP 协议的源生成序列化上下文（AOT / 裁剪安全）。
/// </summary>
/// <remarks>
/// <see cref="JsonSourceGenerationOptionsAttribute"/> 没有 <c>Encoder</c> 参数，
/// 运行时请优先使用 <see cref="HealthProtoJson.Context"/> 以保持中文不转义与统一选项。
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IncidentSeverity))]
[JsonSerializable(typeof(JobRegistrationSpec))]
[JsonSerializable(typeof(List<JobRegistrationSpec>))]
[JsonSerializable(typeof(BotRegisterRequest))]
[JsonSerializable(typeof(BotRegisterResponse))]
[JsonSerializable(typeof(HeartbeatRequest))]
[JsonSerializable(typeof(JobStartRequest))]
[JsonSerializable(typeof(JobFinishRequest))]
[JsonSerializable(typeof(IncidentReportRequest))]
[JsonSerializable(typeof(BotShutdownRequest))]
[JsonSerializable(typeof(PanelStatusLevel))]
[JsonSerializable(typeof(PanelFieldSpec))]
[JsonSerializable(typeof(List<PanelFieldSpec>))]
[JsonSerializable(typeof(PanelReportRequest))]
[JsonSerializable(typeof(HealthAckResponse))]
public partial class HealthProtoJsonContext : JsonSerializerContext
{
}

/// <summary>Health 内部 HTTP 协议的统一 JSON 序列化设置与上下文。</summary>
public static class HealthProtoJson
{
    /// <summary>紧凑、大小写不敏感、忽略 null、中文不转义。</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>预配置的源生成序列化上下文（收发两端直接复用）。</summary>
    public static readonly HealthProtoJsonContext Context = new(Options);
}
