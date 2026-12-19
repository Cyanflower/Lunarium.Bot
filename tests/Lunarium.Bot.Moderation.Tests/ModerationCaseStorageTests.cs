using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Jobs;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class ModerationCaseStorageTests
{
    private const ulong GuildId = 10001;

    [Fact]
    public async Task CaseStore_PerCaseFiles_ReloadsActiveCases_ReconcilesId_AndWritesAtomically()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var root = Path.Combine(dir, "ModerationCases");
            var now = DateTimeOffset.UtcNow;

            int id1;
            int id2;
            await using (var store = CreateStore(logger, root))
            {
                var c1 = await store.CreateCaseAsync(id => MakeCase(id, ModerationCaseStatus.PendingReview, now, userId: 101));
                var c2 = await store.CreateCaseAsync(id => MakeCase(id, ModerationCaseStatus.PendingReview, now, userId: 102));
                id1 = c1.CaseId;
                id2 = c2.CaseId;

                Assert.Equal(1, id1);
                Assert.Equal(2, id2);
                Assert.True(File.Exists(Path.Combine(root, "cases", "mod-00001.json")));
                Assert.True(File.Exists(Path.Combine(root, "cases", "mod-00002.json")));
                Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));

                var case2JsonBefore = File.ReadAllText(Path.Combine(root, "cases", "mod-00002.json"));
                var updated = await store.UpdateCaseAsync(id1, c => c.OperationLogs.Add(new CaseOperationLog
                {
                    Timestamp = now,
                    ActorId = 9001,
                    Action = "测试更新",
                    Detail = "只应重写 mod-00001.json",
                }));
                Assert.NotNull(updated);
                Assert.Contains(updated.OperationLogs, l => l.Action == "测试更新");
                Assert.Equal(case2JsonBefore, File.ReadAllText(Path.Combine(root, "cases", "mod-00002.json")));
                Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
            }

            // 重启重载：活跃单据恢复到内存，下一编号继续递增不复用
            await using var reloaded = CreateStore(logger, root);
            Assert.NotNull(reloaded.GetCase(id1));
            Assert.NotNull(reloaded.GetCase(id2));
            Assert.NotNull(reloaded.FindPendingCase(GuildId, 101));

            var c3 = await reloaded.CreateCaseAsync(id => MakeCase(id, ModerationCaseStatus.PendingReview, now, userId: 103));
            Assert.Equal(3, c3.CaseId);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task CaseStore_ArchivesOldTerminalCases_ReadsArchiveOnDemand_AndSupportsArchiveUpdateOrReopen()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var root = Path.Combine(dir, "ModerationCases");
            var now = DateTimeOffset.UtcNow;
            var old = now.AddDays(-10);

            await using (var store = CreateStore(logger, root))
            {
                var oldExecuted = await store.CreateCaseAsync(id =>
                    MakeCase(id, ModerationCaseStatus.Executed, old, userId: 201));
                var oldDismissed = await store.CreateCaseAsync(id =>
                    MakeCase(id, ModerationCaseStatus.DismissedByAi, old, userId: 202));
                var recentExecuted = await store.CreateCaseAsync(id =>
                    MakeCase(id, ModerationCaseStatus.Executed, now.AddDays(-1), userId: 203));
                var oldPending = await store.CreateCaseAsync(id =>
                    MakeCase(id, ModerationCaseStatus.PendingReview, old, userId: 204));
                var oldPartial = await store.CreateCaseAsync(id =>
                    MakeCase(id, ModerationCaseStatus.PartialFailed, old, userId: 205));

                var archived = await store.ArchiveTerminalCasesAsync(now, TimeSpan.FromDays(7));
                Assert.Equal(2, archived);

                var localData = new ModerationCaseLocalData(logger, root);
                Assert.True(localData.ExistsArchived(oldExecuted.CaseId));
                Assert.False(localData.ExistsActive(oldExecuted.CaseId));
                Assert.True(localData.ExistsArchived(oldDismissed.CaseId));
                Assert.False(localData.ExistsActive(oldDismissed.CaseId));
                Assert.True(localData.ExistsActive(recentExecuted.CaseId));
                Assert.True(localData.ExistsActive(oldPending.CaseId));
                Assert.True(localData.ExistsActive(oldPartial.CaseId));

                // 归档单据仍可按需读取
                Assert.Equal(ModerationCaseStatus.Executed, store.GetCase(oldExecuted.CaseId)!.Status);

                // 归档单据修改后仍保持归档
                var revoked = await store.UpdateCaseAsync(oldExecuted.CaseId, c =>
                {
                    c.Status = ModerationCaseStatus.Revoked;
                    c.OperationLogs.Add(new CaseOperationLog
                    {
                        Timestamp = now,
                        ActorId = 9001,
                        Action = "撤销记录",
                        Detail = "归档单据更新测试",
                    });
                });
                Assert.NotNull(revoked);
                Assert.Equal(ModerationCaseStatus.Revoked, revoked.Status);
                Assert.True(localData.ExistsArchived(oldExecuted.CaseId));
                Assert.False(localData.ExistsActive(oldExecuted.CaseId));

                // 归档 AI 放行单据被人工捞回：转 PendingReview 并移回活跃目录
                var reopened = await store.UpdateCaseAsync(oldDismissed.CaseId, c =>
                {
                    c.Status = ModerationCaseStatus.PendingReview;
                    c.OperationLogs.Add(new CaseOperationLog
                    {
                        Timestamp = now,
                        ActorId = 9002,
                        Action = "人工捞回",
                        Detail = "归档单据捞回测试",
                    });
                });
                Assert.NotNull(reopened);
                Assert.Equal(ModerationCaseStatus.PendingReview, reopened.Status);
                Assert.True(localData.ExistsActive(oldDismissed.CaseId));
                Assert.False(localData.ExistsArchived(oldDismissed.CaseId));
                Assert.NotNull(store.FindPendingCase(GuildId, 202));
            }

            // 重启后：归档单据按需可读，已移回活跃目录的单据正常加载
            await using var reloaded = CreateStore(logger, root);
            Assert.Equal(ModerationCaseStatus.PendingReview, reloaded.GetCase(2)!.Status);
            Assert.NotNull(reloaded.FindPendingCase(GuildId, 202));
            Assert.Equal(ModerationCaseStatus.Revoked, reloaded.GetCase(1)!.Status);
            Assert.NotNull(reloaded.GetCase(3));
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task CaseStore_CorruptSingleFile_IsSkipped_WithoutBlockingOthers_AndArchiveJobWorks()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var root = Path.Combine(dir, "ModerationCases");
            var now = DateTimeOffset.UtcNow;
            var localData = new ModerationCaseLocalData(logger, root);

            await using (var store = CreateStore(logger, root))
            {
                await store.CreateCaseAsync(id => MakeCase(id, ModerationCaseStatus.Executed, now.AddDays(-8), userId: 301));
            }

            // 手工放入一份损坏单据文件
            Directory.CreateDirectory(localData.ActiveRoot);
            File.WriteAllText(Path.Combine(localData.ActiveRoot, "mod-00099.json"), "{ broken json");

            await using var reloaded = CreateStore(logger, root);
            Assert.NotNull(reloaded.GetCase(1));
            Assert.Null(reloaded.GetCase(99));

            // 发号器对账会把损坏文件编号也纳入最大编号，避免复用
            var next = await reloaded.CreateCaseAsync(id => MakeCase(id, ModerationCaseStatus.PendingReview, now, userId: 302));
            Assert.Equal(100, next.CaseId);

            // 归档 Job 会归档超过 7 天的终态单据
            var job = new ModerationCaseArchiveJob(logger, reloaded);
            await job.ExecuteAsync();
            Assert.True(localData.ExistsArchived(1));
            Assert.False(localData.ExistsActive(1));
            Assert.NotNull(reloaded.GetCase(1));
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    private static ModerationCaseStore CreateStore(ILogger logger, string root) =>
        new(logger, new ModerationCaseLocalData(logger, root));

    private static ModerationCase MakeCase(
        int caseId,
        ModerationCaseStatus status,
        DateTimeOffset lastUpdatedAt,
        ulong userId) => new()
    {
        CaseId = caseId,
        GuildId = GuildId,
        TargetUserId = userId,
        TargetDisplayName = $"User-{userId}",
        IsOpViolation = false,
        Source = ModerationCaseSource.AutoDetected,
        Status = status,
        CreatedAt = lastUpdatedAt,
        LastUpdatedAt = lastUpdatedAt,
        TriggeredRules = [ModerationRuleKind.NonOpCrossThreadSweep],
        TriggerSummary = "测试单据",
    };

    private static ILogger CreateLogger() => new LoggerBuilder().SetLoggerName($"CaseStoreTest-{Guid.NewGuid():N}").Build();

    private static async Task DisposeLoggerAsync(ILogger logger)
    {
        if (logger is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lunarium-case-store-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }
}
