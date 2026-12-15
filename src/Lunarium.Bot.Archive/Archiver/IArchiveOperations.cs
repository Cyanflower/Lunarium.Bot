namespace Lunarium.Bot.Archive.Archiver;

/// <summary>
/// 归档 / 锁帖的核心操作集合。
/// <para>
/// 抽成接口是为了让内部 HTTP RPC 层可以脱离 Discord 客户端做集成测试；
/// 生产实现始终是 <see cref="ArchiveOperationService"/>。
/// </para>
/// </summary>
public interface IArchiveOperations
{
    Task<ArchivePriorityAddResult> AddPriorityAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        string reason,
        DateTimeOffset? expireAt,
        bool archiveImmediately,
        bool onlyExtendExpiration,
        CancellationToken cancellationToken);

    Task<ArchivePriorityRemoveResult> RemovePriorityAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        CancellationToken cancellationToken);

    Task<ArchiveThreadLockResult> LockThreadAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        string reason,
        DateTimeOffset? expireAt,
        bool onlyExtendExpiration,
        CancellationToken cancellationToken);

    Task<ArchiveThreadUnlockResult> UnlockThreadAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        bool keepArchived,
        CancellationToken cancellationToken);
}
