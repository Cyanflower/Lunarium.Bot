using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Model;

/// <summary>
/// <c>Lunarium.Bot.HealthMonitor</c> 持久化文档的源生成 JSON 序列化上下文（AOT / 裁剪安全）。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(MonitorRegistryDocument))]
[JsonSerializable(typeof(GuildDashboardBinding))]
[JsonSerializable(typeof(List<GuildDashboardBinding>))]
[JsonSerializable(typeof(PanelMessageBinding))]
[JsonSerializable(typeof(List<PanelMessageBinding>))]
[JsonSerializable(typeof(List<ulong>))]
[JsonSerializable(typeof(BotRegistryEntry))]
[JsonSerializable(typeof(List<BotRegistryEntry>))]
[JsonSerializable(typeof(BotCardBinding))]
[JsonSerializable(typeof(List<BotCardBinding>))]
[JsonSerializable(typeof(BotHealthStatus))]
[JsonSerializable(typeof(JobRegistrationSpec))]
[JsonSerializable(typeof(List<JobRegistrationSpec>))]
public partial class HealthMonitorJsonContext : JsonSerializerContext
{
}

/// <summary>HealthMonitor 持久化 JSON 序列化设置与上下文。</summary>
public static class HealthMonitorJson
{
    /// <summary>带缩进、大小写不敏感、保留中文原文。</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>预配置的源生成序列化上下文。</summary>
    public static readonly HealthMonitorJsonContext Context = new(Options);
}
