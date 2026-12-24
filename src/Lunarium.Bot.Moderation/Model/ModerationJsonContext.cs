using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lunarium.Bot.Moderation.Triage;

namespace Lunarium.Bot.Moderation.Model;

/// <summary>
/// <c>Lunarium.Bot.Moderation</c> 的统一源生成 JSON 上下文（持久化文档 + AI 工具与裁决模型）。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MessageWindowDocument))]
[JsonSerializable(typeof(ViolationLedgerDocument))]
[JsonSerializable(typeof(ScriptPenaltyDocument))]
[JsonSerializable(typeof(ModerationCaseDocument))]
[JsonSerializable(typeof(ModerationCase))]
[JsonSerializable(typeof(CouncilTranscript))]
[JsonSerializable(typeof(CouncilMemberOpinion))]
[JsonSerializable(typeof(CouncilSupplementItem))]
[JsonSerializable(typeof(TriageVerdict))]
[JsonSerializable(typeof(MagiEvidenceRequest))]
[JsonSerializable(typeof(MagiMemberR1Output))]
[JsonSerializable(typeof(MagiMemberR2Output))]
[JsonSerializable(typeof(MagiSolomonOutput))]
[JsonSerializable(typeof(GetThreadContextArgs))]
[JsonSerializable(typeof(GetThreadContextResult))]
[JsonSerializable(typeof(GetUserRecentMessagesArgs))]
[JsonSerializable(typeof(GetUserRecentMessagesResult))]
[JsonSerializable(typeof(GetThreadMetaArgs))]
[JsonSerializable(typeof(GetThreadMetaResult))]
[JsonSerializable(typeof(GetUserViolationHistoryArgs))]
[JsonSerializable(typeof(GetUserViolationHistoryResult))]
internal sealed partial class ModerationJsonContext : JsonSerializerContext
{
    public static readonly ModerationJsonContext Relaxed = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    /// <summary>单张单据独立文件序列化：缩进 + 中文不转义，便于直接打开排查。</summary>
    public static readonly ModerationJsonContext CaseFile = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
