using System.Text.Json.Serialization;

namespace Lunarium.Bot.Archive.Archiver;

/// <summary>优先归档的持久化文档（按服务器分桶）。</summary>
public sealed class PriorityArchiveDocument
{
    public int Version { get; set; } = 1;

    public List<PriorityArchiveGuildEntry> Guilds { get; set; } = [];
}

/// <summary>一个服务器的优先归档条目。</summary>
public sealed class PriorityArchiveGuildEntry
{
    public ulong GuildId { get; set; }

    public List<PriorityArchiveEntry> Threads { get; set; } = [];
}

/// <summary>
/// 一条优先归档记录。
/// <para>持久化模型：字段名会直接落盘，改名需要迁移。</para>
/// </summary>
public sealed class PriorityArchiveEntry
{
    /// <summary>目标帖子 Id。</summary>
    public ulong ThreadId { get; set; }

    /// <summary>帖子作者（<c>RestThreadChannel.OwnerId</c>）；0 表示未知。</summary>
    public ulong AuthorId { get; set; }

    /// <summary>添加/更新该条目的用户 Id。</summary>
    public ulong AddedBy { get; set; }

    /// <summary>添加时间。</summary>
    public DateTimeOffset AddedAt { get; set; }

    /// <summary>添加原因。</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>到期时间；<c>null</c> 表示永久。</summary>
    public DateTimeOffset? ExpireAt { get; set; }

    /// <summary>复制一份可安全修改的快照。</summary>
    public PriorityArchiveEntry Clone()
    {
        return new PriorityArchiveEntry
        {
            ThreadId = ThreadId,
            AuthorId = AuthorId,
            AddedBy = AddedBy,
            AddedAt = AddedAt,
            Reason = Reason,
            ExpireAt = ExpireAt,
        };
    }
}

/// <summary><see cref="PriorityArchiveService.AddOrUpdateAsync"/> 的结果。</summary>
public readonly record struct PriorityArchiveUpsertResult(
    bool IsUpdated,
    PriorityArchiveEntry EffectiveEntry,
    PriorityArchiveEntry? Previous);

/// <summary><see cref="PriorityArchiveService.RemoveAsync"/> 的结果。</summary>
public readonly record struct PriorityArchiveRemoveResult(bool Removed, PriorityArchiveEntry? Entry);

/// <summary>优先归档的源生成 JSON 上下文（AOT/裁剪下必须走 TypeInfo 重载）。</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PriorityArchiveDocument))]
internal partial class PriorityArchiveJsonContext : JsonSerializerContext
{
}
