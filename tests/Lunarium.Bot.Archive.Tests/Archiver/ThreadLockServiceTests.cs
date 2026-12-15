using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.Tests.TestSupport;
using Lunarium.Common.Caching;
using Lunarium.Logging;

namespace Lunarium.Bot.Archive.Tests.Archiver;

public sealed class ThreadLockServiceTests
{
    [Fact]
    public async Task AddOrUpdate_OnlyExtend_PreservesPermanentExpiration()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        await service.AddOrUpdateAsync(1, NewEntry(10, expireAt: null), false, CancellationToken.None);
        var result = await service.AddOrUpdateAsync(
            1,
            NewEntry(10, DateTimeOffset.UtcNow.AddHours(1)),
            onlyExtendExpiration: true,
            CancellationToken.None);

        Assert.Null(result.EffectiveEntry.ExpireAt);
    }

    [Fact]
    public async Task AddOrUpdate_OnlyExtend_KeepsLaterExpiration()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        var now = DateTimeOffset.UtcNow;
        var later = now.AddHours(2);
        await service.AddOrUpdateAsync(1, NewEntry(10, later), false, CancellationToken.None);

        var result = await service.AddOrUpdateAsync(
            1,
            NewEntry(10, now.AddHours(1)),
            onlyExtendExpiration: true,
            CancellationToken.None);

        Assert.Equal(later, result.EffectiveEntry.ExpireAt);
    }

    [Fact]
    public async Task AddOrUpdate_OnlyExtend_ExtendsToLaterExpiration()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        var now = DateTimeOffset.UtcNow;
        await service.AddOrUpdateAsync(1, NewEntry(10, now.AddHours(1)), false, CancellationToken.None);

        var later = now.AddHours(2);
        var result = await service.AddOrUpdateAsync(
            1,
            NewEntry(10, later),
            onlyExtendExpiration: true,
            CancellationToken.None);

        Assert.Equal(later, result.EffectiveEntry.ExpireAt);
    }

    [Fact]
    public async Task AddOrUpdate_ResetsUnlockRetryState()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        var entry = NewEntry(10, DateTimeOffset.UtcNow.AddHours(1));
        await service.AddOrUpdateAsync(1, entry, false, CancellationToken.None);
        await service.RecordUnlockFailureAsync(
            1,
            10,
            DateTimeOffset.UtcNow.AddMinutes(10),
            3,
            CancellationToken.None,
            expectedLockedAt: entry.LockedAt);

        var result = await service.AddOrUpdateAsync(1, NewEntry(10, DateTimeOffset.UtcNow.AddHours(2)), false, CancellationToken.None);

        Assert.Equal(0, result.EffectiveEntry.UnlockAttempts);
        Assert.Null(result.EffectiveEntry.NextRetryAt);
    }

    [Fact]
    public async Task AddOrUpdate_OnlyExtend_ResetsRetryStateSoNewExpiryIsNotBlocked()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        var now = DateTimeOffset.UtcNow;
        var first = NewEntry(10, now.AddMinutes(10));
        await service.AddOrUpdateAsync(1, first, false, CancellationToken.None);
        await service.RecordUnlockFailureAsync(
            1,
            10,
            now.AddHours(1),
            3,
            CancellationToken.None,
            expectedLockedAt: first.LockedAt);

        var newExpiry = now.AddMinutes(30);
        var result = await service.AddOrUpdateAsync(
            1,
            NewEntry(10, newExpiry),
            onlyExtendExpiration: true,
            CancellationToken.None);

        Assert.Equal(0, result.EffectiveEntry.UnlockAttempts);
        Assert.Null(result.EffectiveEntry.NextRetryAt);

        var due = service.GetDueUnlocks(1, newExpiry.AddSeconds(1));
        Assert.Equal(10UL, Assert.Single(due).ThreadId);
    }

    [Fact]
    public async Task RecordUnlockFailure_ExhaustsAndRemovesEntry()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        var entry = NewEntry(10, DateTimeOffset.UtcNow.AddHours(1));
        await service.AddOrUpdateAsync(1, entry, false, CancellationToken.None);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var result = await service.RecordUnlockFailureAsync(
                1,
                10,
                DateTimeOffset.UtcNow.AddMinutes(10),
                3,
                CancellationToken.None,
                expectedLockedAt: entry.LockedAt);

            Assert.Equal(attempt, result.Attempts);
            Assert.Equal(attempt == 3, result.Exhausted);
        }

        Assert.Empty(service.ListActive(1));
    }

    [Fact]
    public async Task GetDueUnlocks_FiltersByExpireAndRetryTime()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        var now = DateTimeOffset.UtcNow;
        await service.AddOrUpdateAsync(1, NewEntry(10, now.AddMinutes(-1)), false, CancellationToken.None);
        await service.AddOrUpdateAsync(1, NewEntry(11, now.AddHours(1)), false, CancellationToken.None);

        var retryEntry = NewEntry(12, now.AddMinutes(-1));
        await service.AddOrUpdateAsync(1, retryEntry, false, CancellationToken.None);
        await service.RecordUnlockFailureAsync(
            1,
            12,
            now.AddHours(1),
            3,
            CancellationToken.None,
            expectedLockedAt: retryEntry.LockedAt);

        var due = service.GetDueUnlocks(1, now);

        Assert.Equal(10UL, Assert.Single(due).ThreadId);
    }

    [Fact]
    public async Task Remove_ExpectedLockedAt_RejectsStaleRemoval()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        var entry = NewEntry(10, DateTimeOffset.UtcNow.AddHours(1));
        await service.AddOrUpdateAsync(1, entry, false, CancellationToken.None);

        var stale = await service.RemoveAsync(
            1,
            10,
            CancellationToken.None,
            expectedLockedAt: entry.LockedAt.AddSeconds(1));
        Assert.False(stale.Removed);

        var removed = await service.RemoveAsync(
            1,
            10,
            CancellationToken.None,
            expectedLockedAt: entry.LockedAt);
        Assert.True(removed.Removed);
        Assert.Empty(service.ListActive(1));
    }

    [Fact]
    public async Task AddOrUpdate_ReturnsSnapshotAndStoresPrivateCopy()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new ThreadLockService(logger, store);

        var now = DateTimeOffset.UtcNow;
        var entry = NewEntry(10, now.AddHours(1));
        var result = await service.AddOrUpdateAsync(1, entry, false, CancellationToken.None);

        result.EffectiveEntry.Reason = "结果被外部修改";
        entry.Reason = "入参被外部修改";

        var stored = Assert.Single(service.ListActive(1));
        Assert.Equal("测试原因", stored.Reason);
    }

    [Fact]
    public async Task Persistence_ReloadsEntries()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();

        var store1 = CreateStore(temp, logger);
        var service1 = new ThreadLockService(logger, store1);
        await service1.AddOrUpdateAsync(
            1,
            NewEntry(10, DateTimeOffset.UtcNow.AddHours(1)),
            false,
            CancellationToken.None);
        await service1.DisposeAsync();
        await store1.DisposeAsync();

        await using var store2 = CreateStore(temp, logger);
        await using var service2 = new ThreadLockService(logger, store2);

        var entry = Assert.Single(service2.ListActive(1));
        Assert.Equal(10UL, entry.ThreadId);
    }

    private static JsonDocumentStore<ThreadLockDocument> CreateStore(
        TempDirectory temp,
        ILogger logger)
    {
        return new JsonDocumentStore<ThreadLockDocument>(
            documentName: "ThreadLock",
            typeInfo: ThreadLockJsonContext.Default.ThreadLockDocument,
            logError: ex => logger.Error(ex, "测试锁帖存储失败"),
            allowCorruptRebuild: true,
            storageDirectory: temp.Path);
    }

    private static ThreadLockEntry NewEntry(
        ulong threadId,
        DateTimeOffset? expireAt,
        DateTimeOffset? nextRetryAt = null)
    {
        return new ThreadLockEntry
        {
            ThreadId = threadId,
            AuthorId = 100,
            LockedBy = 200,
            LockedAt = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero),
            Reason = "测试原因",
            ExpireAt = expireAt,
            NextRetryAt = nextRetryAt,
        };
    }
}
