using System.Text.Json.Serialization;

namespace Lunarium.Bot.Archive.Archiver;

/// <summary>临时锁帖的持久化文档（按服务器分桶）。</summary>
public sealed class ThreadLockDocument
{
    public int Version { get; set; } = 1;

    public List<ThreadLockGuildEntry> Guilds { get; set; } = [];
}

/// <summary>一个服务器的锁帖条目。</summary>
public sealed class ThreadLockGuildEntry
{
    public ulong GuildId { get; set; }

    public List<ThreadLockEntry> Threads { get; set; } = [];
}

/// <summary>
/// 一条临时/永久锁帖记录。
/// <para>持久化模型：字段名会直接落盘，改名需要迁移。</para>
/// </summary>
public sealed class ThreadLockEntry
{
    /// <summary>目标帖子 Id。</summary>
    public ulong ThreadId { get; set; }

    /// <summary>帖子作者（<c>RestThreadChannel.OwnerId</c>）；0 表示未知。</summary>
    public ulong AuthorId { get; set; }

    /// <summary>锁定该帖子的用户 Id。</summary>
    public ulong LockedBy { get; set; }

    /// <summary>锁定时间。</summary>
    public DateTimeOffset LockedAt { get; set; }

    /// <summary>锁帖原因。</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// 自动解锁时间；<c>null</c> 表示永久锁帖。
    /// 永久锁帖仍会落盘，以便列表展示与 <c>OnlyExtendExpiration</c> 保护。
    /// </summary>
    public DateTimeOffset? ExpireAt { get; set; }

    /// <summary>
    /// 自动解锁连续失败次数。
    /// 每次通过 <see cref="ThreadLockService.AddOrUpdateAsync"/> 写入新的锁定动作都会重置为 0。
    /// </summary>
    public int UnlockAttempts { get; set; }

    /// <summary>
    /// 下一次自动解锁重试时间；<c>null</c> 表示立即可处理。
    /// 每次通过 <see cref="ThreadLockService.AddOrUpdateAsync"/> 写入新的锁定动作都会重置为 <c>null</c>，
    /// 不继承上一轮锁定周期的失败退避。
    /// </summary>
    public DateTimeOffset? NextRetryAt { get; set; }

    /// <summary>复制一份可安全修改的快照。</summary>
    public ThreadLockEntry Clone()
    {
        return new ThreadLockEntry
        {
            ThreadId = ThreadId,
            AuthorId = AuthorId,
            LockedBy = LockedBy,
            LockedAt = LockedAt,
            Reason = Reason,
            ExpireAt = ExpireAt,
            UnlockAttempts = UnlockAttempts,
            NextRetryAt = NextRetryAt,
        };
    }
}

/// <summary><see cref="ThreadLockService.AddOrUpdateAsync"/> 的结果。</summary>
public readonly record struct ThreadLockUpsertResult(
    bool IsUpdated,
    ThreadLockEntry EffectiveEntry,
    ThreadLockEntry? Previous);

/// <summary><see cref="ThreadLockService.RemoveAsync"/> 的结果。</summary>
public readonly record struct ThreadLockRemoveResult(bool Removed, ThreadLockEntry? Entry);

/// <summary><see cref="ThreadLockService.RecordUnlockFailureAsync"/> 的结果。</summary>
public readonly record struct ThreadLockUnlockFailureResult(
    bool Exhausted,
    int Attempts,
    ThreadLockEntry? Entry);

/// <summary>锁帖的源生成 JSON 上下文（AOT/裁剪下必须走 TypeInfo 重载）。</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ThreadLockDocument))]
internal partial class ThreadLockJsonContext : JsonSerializerContext
{
}
