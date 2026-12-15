using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.Tests.TestSupport;
using Lunarium.Common.Caching;
using Lunarium.Logging;

namespace Lunarium.Bot.Archive.Tests.Archiver;

public sealed class PriorityArchiveServiceTests
{
    [Fact]
    public async Task AddOrUpdate_OnlyExtend_PreservesPermanentExpiration()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new PriorityArchiveService(logger, store);

        await service.AddOrUpdateAsync(1, NewEntry(10, expireAt: null), CancellationToken.None);
        var result = await service.AddOrUpdateAsync(
            1,
            NewEntry(10, DateTimeOffset.UtcNow.AddHours(1)),
            CancellationToken.None,
            onlyExtendExpiration: true);

        Assert.Null(result.EffectiveEntry.ExpireAt);
    }

    [Fact]
    public async Task AddOrUpdate_OnlyExtend_KeepsLaterExpiration()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new PriorityArchiveService(logger, store);

        var now = DateTimeOffset.UtcNow;
        var later = now.AddHours(2);
        await service.AddOrUpdateAsync(1, NewEntry(10, later), CancellationToken.None);

        var result = await service.AddOrUpdateAsync(
            1,
            NewEntry(10, now.AddHours(1)),
            CancellationToken.None,
            onlyExtendExpiration: true);

        Assert.Equal(later, result.EffectiveEntry.ExpireAt);
    }

    [Fact]
    public async Task AddOrUpdate_ExpiredPrevious_IsTreatedAsNew()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new PriorityArchiveService(logger, store);

        var now = DateTimeOffset.UtcNow;
        await service.AddOrUpdateAsync(1, NewEntry(10, now.AddMinutes(-1)), CancellationToken.None);

        var expireAt = now.AddHours(1);
        var result = await service.AddOrUpdateAsync(
            1,
            NewEntry(10, expireAt),
            CancellationToken.None,
            onlyExtendExpiration: true);

        Assert.False(result.IsUpdated);
        Assert.Equal(expireAt, result.EffectiveEntry.ExpireAt);
    }

    [Fact]
    public async Task GetActiveMapAndPrune_RemovesExpiredEntries()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new PriorityArchiveService(logger, store);

        var now = DateTimeOffset.UtcNow;
        await service.AddOrUpdateAsync(1, NewEntry(10, now.AddMinutes(-1)), CancellationToken.None);
        await service.AddOrUpdateAsync(1, NewEntry(11, now.AddHours(1)), CancellationToken.None);

        var active = service.GetActiveMapAndPrune(1, now);

        Assert.Equal(11UL, Assert.Single(active).Key);
        Assert.Equal(11UL, Assert.Single(service.ListActive(1, now)).ThreadId);
    }

    [Fact]
    public async Task IsStillActive_ChecksExpiration()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new PriorityArchiveService(logger, store);

        var now = DateTimeOffset.UtcNow;
        await service.AddOrUpdateAsync(1, NewEntry(10, now.AddHours(1)), CancellationToken.None);
        await service.AddOrUpdateAsync(1, NewEntry(11, now.AddMinutes(-1)), CancellationToken.None);
        await service.AddOrUpdateAsync(1, NewEntry(12, expireAt: null), CancellationToken.None);

        Assert.True(service.IsStillActive(1, 10, now));
        Assert.False(service.IsStillActive(1, 11, now));
        Assert.True(service.IsStillActive(1, 12, now));
    }

    [Fact]
    public async Task AddOrUpdate_ReturnsSnapshotAndStoresPrivateCopy()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new PriorityArchiveService(logger, store);

        var now = DateTimeOffset.UtcNow;
        var entry = NewEntry(10, now.AddHours(1));
        var result = await service.AddOrUpdateAsync(1, entry, CancellationToken.None);

        result.EffectiveEntry.Reason = "结果被外部修改";
        entry.Reason = "入参被外部修改";

        var stored = Assert.Single(service.ListActive(1, now));
        Assert.Equal("测试原因", stored.Reason);
    }

    [Fact]
    public async Task ListActive_ReturnsSnapshots()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new PriorityArchiveService(logger, store);

        var now = DateTimeOffset.UtcNow;
        await service.AddOrUpdateAsync(1, NewEntry(10, now.AddHours(1)), CancellationToken.None);

        var first = Assert.Single(service.ListActive(1, now));
        first.Reason = "被外部修改";

        var second = Assert.Single(service.ListActive(1, now));
        Assert.Equal("测试原因", second.Reason);
    }

    [Fact]
    public async Task GetActiveMapAndPrune_ReturnsSnapshots()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        await using var service = new PriorityArchiveService(logger, store);

        var now = DateTimeOffset.UtcNow;
        await service.AddOrUpdateAsync(1, NewEntry(10, now.AddHours(1)), CancellationToken.None);

        var map = service.GetActiveMapAndPrune(1, now);
        map[10].Reason = "被外部修改";

        var stored = Assert.Single(service.ListActive(1, now));
        Assert.Equal("测试原因", stored.Reason);
    }

    [Fact]
    public async Task Persistence_ReloadsEntries()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();

        var store1 = CreateStore(temp, logger);
        var service1 = new PriorityArchiveService(logger, store1);
        await service1.AddOrUpdateAsync(
            1,
            NewEntry(10, DateTimeOffset.UtcNow.AddHours(1)),
            CancellationToken.None);
        await service1.DisposeAsync();
        await store1.DisposeAsync();

        await using var store2 = CreateStore(temp, logger);
        await using var service2 = new PriorityArchiveService(logger, store2);

        var entry = Assert.Single(service2.ListActive(1, DateTimeOffset.UtcNow));
        Assert.Equal(10UL, entry.ThreadId);
    }

    private static JsonDocumentStore<PriorityArchiveDocument> CreateStore(
        TempDirectory temp,
        ILogger logger)
    {
        return new JsonDocumentStore<PriorityArchiveDocument>(
            documentName: "PriorityArchive",
            typeInfo: PriorityArchiveJsonContext.Default.PriorityArchiveDocument,
            logError: ex => logger.Error(ex, "测试优先归档存储失败"),
            allowCorruptRebuild: true,
            storageDirectory: temp.Path);
    }

    private static PriorityArchiveEntry NewEntry(ulong threadId, DateTimeOffset? expireAt)
    {
        return new PriorityArchiveEntry
        {
            ThreadId = threadId,
            AuthorId = 100,
            AddedBy = 200,
            AddedAt = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero),
            Reason = "测试原因",
            ExpireAt = expireAt,
        };
    }
}
