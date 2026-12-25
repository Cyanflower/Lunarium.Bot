using Lunarium.Bot.Proto.Health;
using Lunarium.Bot.Ticket.Tests.TestSupport;
using Lunarium.Bot.Ticket.TicketService;

namespace Lunarium.Bot.Ticket.Tests.TicketService;

public sealed class TicketCooldownAndDeletionQueueTests
{
    [Fact]
    public async Task TicketCooldownStore_PersistsPrunesTempPermissions_AndReportsCorruptFile()
    {
        using var dir = new TempDirectory();
        var reporter = new RecordingTicketHealthReporter();
        var localData = new TicketLocalData(TestLoggers.Create("CdData"), dir.Path, reporter);
        var store = new TicketCooldownStore(TestLoggers.Create("CdStore"), localData, reporter);
        var now = DateTimeOffset.UtcNow;

        // 临时许可时长边界检查
        Assert.False(store.GrantTempPermission(1UL, 2UL, TimeSpan.Zero, now, out _));
        Assert.False(store.GrantTempPermission(1UL, 2UL, TimeSpan.FromHours(73), now, out _));
        Assert.True(store.GrantTempPermission(1UL, 2UL, TimeSpan.FromHours(2), now, out var expiry));
        Assert.Equal(expiry, store.GetTempPermissionExpiry(1UL, 2UL, now));

        // 记录提交冷却与过期清理（写入一条 40 天前记录和一条已过期临时许可）
        store.Record(1UL, 2UL, now.AddHours(-1));
        store.Record(1UL, 9UL, now.AddDays(-40));
        Assert.True(store.GrantTempPermission(1UL, 8UL, TimeSpan.FromHours(1), now.AddHours(-2), out _));
        await store.SaveAsync();

        var reloaded = new TicketCooldownStore(TestLoggers.Create("CdReload"), localData, reporter);
        reloaded.Load();
        Assert.NotNull(reloaded.GetRemaining(1UL, 2UL, TimeSpan.FromHours(12), now));
        Assert.Null(reloaded.GetRemaining(1UL, 9UL, TimeSpan.FromDays(60), now));
        Assert.NotNull(reloaded.GetTempPermissionExpiry(1UL, 2UL, now));
        Assert.Null(reloaded.GetTempPermissionExpiry(1UL, 8UL, now));

        // 临时许可只能消费一次
        Assert.True(reloaded.TryConsumeTempPermission(1UL, 2UL, now));
        Assert.False(reloaded.TryConsumeTempPermission(1UL, 2UL, now));

        // 文件损坏时清空并上报 Warning
        dir.WriteFile("cooldowns.json", "{not-json");
        reloaded.Load();
        Assert.Null(reloaded.GetRemaining(1UL, 2UL, TimeSpan.FromHours(12), now));
        Assert.Contains(reporter.Incidents, i =>
            i.Category == "Storage" &&
            i.Severity == IncidentSeverity.Warning &&
            i.DedupeKey == "cooldown-load");
    }

    [Fact]
    public async Task TicketDeletionQueue_DeduplicatesBacksOffAbandonsPrunes_AndReportsCorruptFile()
    {
        using var dir = new TempDirectory();
        var reporter = new RecordingTicketHealthReporter();
        var localData = new TicketLocalData(TestLoggers.Create("DelData"), dir.Path, reporter);
        var queue = new TicketDeletionQueue(TestLoggers.Create("DelQueue"), localData, reporter);
        var now = DateTimeOffset.UtcNow;

        // 同一频道覆盖去重
        queue.Enqueue(10UL, 100UL, 1, now.AddMinutes(-1));
        queue.Enqueue(10UL, 100UL, 2, now.AddSeconds(-5));
        queue.Enqueue(10UL, 200UL, 3, now.AddMinutes(20));

        var due = queue.GetDue(now);
        Assert.Single(due);
        Assert.Equal(2, due[0].TicketId);

        // 连续失败：前两次 5m 退避，第三次放弃并移除
        Assert.False(queue.RecordFailure(100UL, now));
        Assert.Empty(queue.GetDue(now.AddMinutes(4)));
        Assert.Equal(2, Assert.Single(queue.GetDue(now.AddMinutes(5))).TicketId);

        Assert.False(queue.RecordFailure(100UL, now.AddMinutes(5)));
        Assert.Equal(2, Assert.Single(queue.GetDue(now.AddMinutes(10))).TicketId);

        Assert.True(queue.RecordFailure(100UL, now.AddMinutes(10)));
        Assert.Empty(queue.GetDue(now.AddMinutes(15)));

        queue.Enqueue(10UL, 300UL, 4, now.AddDays(-35)); // 超过 30 天保留期，Load 时应丢弃
        await queue.SaveAsync();

        var reloaded = new TicketDeletionQueue(TestLoggers.Create("DelReload"), localData, reporter);
        reloaded.Load();
        Assert.Empty(reloaded.GetDue(now));
        Assert.Equal(3, Assert.Single(reloaded.GetDue(now.AddMinutes(21))).TicketId); // 仅保留 200UL（300UL 已过期被丢弃）

        // 文件损坏时清空并上报 Warning
        dir.WriteFile("pending-deletions.json", "[corrupt");
        reloaded.Load();
        Assert.Empty(reloaded.GetDue(now.AddYears(1)));
        Assert.Contains(reporter.Incidents, i =>
            i.Category == "Storage" &&
            i.Severity == IncidentSeverity.Warning &&
            i.DedupeKey == "deletion-queue-load");
    }
}
