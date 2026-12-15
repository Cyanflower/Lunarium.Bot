using System.Net;

using Lunarium.Bot.Archive.Archiver;

namespace Lunarium.Bot.Archive.Tests.TestSupport;

internal sealed class FakeArchiveOperations : IArchiveOperations
{
    public HttpStatusCode AddStatus { get; set; } = HttpStatusCode.OK;
    public string? AddMessage { get; set; }
    public bool AddIsUpdated { get; set; }
    public DateTimeOffset? AddEffectiveExpireAt { get; set; }
    public Exception? AddException { get; set; }
    public int AddCalls { get; private set; }
    public ulong LastAddThreadId { get; private set; }

    public HttpStatusCode RemoveStatus { get; set; } = HttpStatusCode.OK;
    public string? RemoveMessage { get; set; }
    public int RemoveCalls { get; private set; }

    public HttpStatusCode LockStatus { get; set; } = HttpStatusCode.OK;
    public string? LockMessage { get; set; }
    public bool LockIsUpdated { get; set; }
    public DateTimeOffset? LockEffectiveExpireAt { get; set; }
    public int LockCalls { get; private set; }

    public HttpStatusCode UnlockStatus { get; set; } = HttpStatusCode.OK;
    public string? UnlockMessage { get; set; }
    public bool UnlockWasLocked { get; set; }
    public int UnlockCalls { get; private set; }

    public Task<ArchivePriorityAddResult> AddPriorityAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        string reason,
        DateTimeOffset? expireAt,
        bool archiveImmediately,
        bool onlyExtendExpiration,
        CancellationToken cancellationToken)
    {
        AddCalls++;
        LastAddThreadId = threadId;

        if (AddException is not null)
        {
            throw AddException;
        }

        var entry = AddStatus == HttpStatusCode.OK
            ? new PriorityArchiveEntry { ThreadId = threadId, ExpireAt = AddEffectiveExpireAt }
            : null;

        return Task.FromResult(new ArchivePriorityAddResult(
            AddStatus,
            AddMessage,
            AddIsUpdated,
            entry,
            false,
            false));
    }

    public Task<ArchivePriorityRemoveResult> RemovePriorityAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        CancellationToken cancellationToken)
    {
        RemoveCalls++;

        var entry = RemoveStatus == HttpStatusCode.OK
            ? new PriorityArchiveEntry { ThreadId = threadId }
            : null;

        return Task.FromResult(new ArchivePriorityRemoveResult(
            RemoveStatus,
            RemoveMessage,
            entry,
            false));
    }

    public Task<ArchiveThreadLockResult> LockThreadAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        string reason,
        DateTimeOffset? expireAt,
        bool onlyExtendExpiration,
        CancellationToken cancellationToken)
    {
        LockCalls++;

        var entry = LockStatus == HttpStatusCode.OK
            ? new ThreadLockEntry { ThreadId = threadId, ExpireAt = LockEffectiveExpireAt }
            : null;

        return Task.FromResult(new ArchiveThreadLockResult(
            LockStatus,
            LockMessage,
            LockIsUpdated,
            entry,
            false));
    }

    public Task<ArchiveThreadUnlockResult> UnlockThreadAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        bool keepArchived,
        CancellationToken cancellationToken)
    {
        UnlockCalls++;

        return Task.FromResult(new ArchiveThreadUnlockResult(
            UnlockStatus,
            UnlockMessage,
            UnlockWasLocked,
            null,
            false,
            false));
    }
}
