using Lunarium.Bot.StarHopping.Model;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Bot.StarHopping.Tests.TestSupport;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.Tests;

public sealed class BlacklistServiceTests
{
    private static DocumentStore<BlacklistDocument> CreateStore(TempDirectory temp, ILogger logger)
    {
        return new DocumentStore<BlacklistDocument>(
            documentName: "StarHoppingBlacklist",
            typeInfo: BlacklistJsonContext.Relaxed.BlacklistDocument,
            logError: ex => logger.Warning(ex, "测试存储错误"),
            allowCorruptRebuild: true,
            storageDirectory: temp.Path);
    }

    [Fact]
    public async Task AddOrUpdate_PermanentAndTimed_AreReturnedWhileActive()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        var service = new BlacklistService(logger, store);
        var now = DateTimeOffset.UtcNow;

        await service.AddOrUpdateAsync(10, "  刷屏  ", expiresAtUtc: null, addedBy: 99, now);
        var timedExpiry = now.AddHours(2);
        await service.AddOrUpdateAsync(11, "测试", timedExpiry, addedBy: 99, now);

        var permanent = service.GetActive(10, now.AddYears(10));
        Assert.NotNull(permanent);
        Assert.Equal("刷屏", permanent.Reason);
        Assert.Null(permanent.ExpiresAtUtc);

        var active = service.GetActive(11, now.AddHours(1));
        Assert.NotNull(active);
        Assert.Equal(timedExpiry, active.ExpiresAtUtc);
        Assert.Equal(99UL, active.AddedBy);

        Assert.Null(service.GetActive(11, timedExpiry));
        Assert.Null(service.GetActive(11, timedExpiry.AddSeconds(1)));
    }

    [Fact]
    public async Task AddOrUpdate_SameUser_OverwritesExistingEntry()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        var service = new BlacklistService(logger, store);
        var now = DateTimeOffset.UtcNow;

        await service.AddOrUpdateAsync(10, "旧原因", now.AddMinutes(5), 1, now);
        var newExpiry = now.AddDays(7);
        await service.AddOrUpdateAsync(10, "新原因", newExpiry, 2, now);

        Assert.Single(store.Read().Entries);
        var active = service.GetActive(10, now);
        Assert.NotNull(active);
        Assert.Equal("新原因", active.Reason);
        Assert.Equal(newExpiry, active.ExpiresAtUtc);
        Assert.Equal(2UL, active.AddedBy);
    }

    [Fact]
    public async Task RemoveExpired_RemovesOnlyExpiredEntries_AndPersists()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        var now = DateTimeOffset.UtcNow;

        await using (var store = CreateStore(temp, logger))
        {
            var service = new BlacklistService(logger, store);
            await service.AddOrUpdateAsync(10, "过期", now.AddMinutes(-1), 1, now);
            await service.AddOrUpdateAsync(11, "有效", now.AddHours(1), 1, now);
            await service.AddOrUpdateAsync(12, "永久", null, 1, now);

            var removed = await service.RemoveExpiredAsync(now);

            Assert.Equal(1, removed);
            Assert.Null(service.GetActive(10, now));
            Assert.Equal(2, store.Read().Entries.Count);
        }

        await using (var reopened = CreateStore(temp, logger))
        {
            var entries = reopened.Read().Entries;
            Assert.Equal(2, entries.Count);
            Assert.DoesNotContain(entries, entry => entry.UserId == 10);
            Assert.Contains(entries, entry => entry.UserId == 11);
            Assert.Contains(entries, entry => entry.UserId == 12);
        }
    }

    [Fact]
    public async Task Remove_RemovesEntryAndReturnsIt()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        var service = new BlacklistService(logger, store);
        var now = DateTimeOffset.UtcNow;

        await service.AddOrUpdateAsync(10, "原因", null, 1, now);
        var removed = await service.RemoveAsync(10);

        Assert.NotNull(removed);
        Assert.Equal(10UL, removed.UserId);
        Assert.Null(service.GetActive(10, now));
        Assert.Null(await service.RemoveAsync(10));
        Assert.Empty(store.Read().Entries);
    }

    [Fact]
    public async Task ListActive_OrdersTimedBeforePermanent_AndHidesExpired()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        var service = new BlacklistService(logger, store);
        var now = DateTimeOffset.UtcNow;

        await service.AddOrUpdateAsync(10, "永久", null, 1, now);
        await service.AddOrUpdateAsync(11, "远期", now.AddDays(2), 1, now);
        await service.AddOrUpdateAsync(12, "近期", now.AddHours(1), 1, now);
        await service.AddOrUpdateAsync(13, "已过期", now.AddMinutes(-1), 1, now);

        var active = service.ListActive(now);

        Assert.Equal([12UL, 11UL, 10UL], active.Select(entry => entry.UserId).ToArray());
    }

    [Fact]
    public async Task AddOrUpdate_TruncatesReasonAndFillsEmptyReason()
    {
        using var temp = new TempDirectory();
        var logger = TestLoggers.Create();
        await using var store = CreateStore(temp, logger);
        var service = new BlacklistService(logger, store);
        var now = DateTimeOffset.UtcNow;

        var empty = await service.AddOrUpdateAsync(10, "   ", null, 1, now);
        Assert.Equal("未填写原因", empty.Reason);

        var longReason = new string('x', BlacklistService.MaxReasonLength + 20);
        var truncated = await service.AddOrUpdateAsync(11, longReason, null, 1, now);
        Assert.Equal(BlacklistService.MaxReasonLength, truncated.Reason.Length);
    }
}
