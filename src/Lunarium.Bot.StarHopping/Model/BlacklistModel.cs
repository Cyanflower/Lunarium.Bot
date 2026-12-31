using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lunarium.Bot.StarHopping.Model;

/// <summary>全局黑名单持久化文档。</summary>
public sealed class BlacklistDocument
{
    public int Version { get; set; } = 1;

    public List<BlacklistEntry> Entries { get; set; } = [];
}

/// <summary>
/// 一条全局黑名单记录。
/// <para>字段名会直接落盘，改名需要迁移。</para>
/// </summary>
public sealed class BlacklistEntry
{
    public ulong UserId { get; set; }

    public string Reason { get; set; } = string.Empty;

    public DateTimeOffset AddedAtUtc { get; set; }

    public ulong AddedBy { get; set; }

    /// <summary>到期时间；<c>null</c> 表示永久。</summary>
    public DateTimeOffset? ExpiresAtUtc { get; set; }

    public BlacklistEntry Clone()
    {
        return new BlacklistEntry
        {
            UserId = UserId,
            Reason = Reason,
            AddedAtUtc = AddedAtUtc,
            AddedBy = AddedBy,
            ExpiresAtUtc = ExpiresAtUtc,
        };
    }
}

/// <summary>黑名单持久化源生成上下文（AOT/裁剪安全）。</summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    WriteIndented = true)]
[JsonSerializable(typeof(BlacklistDocument))]
internal partial class BlacklistJsonContext : JsonSerializerContext
{
    /// <summary>缩进 + 中文不转义，便于运维直接打开文件排查。</summary>
    public static readonly BlacklistJsonContext Relaxed = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
