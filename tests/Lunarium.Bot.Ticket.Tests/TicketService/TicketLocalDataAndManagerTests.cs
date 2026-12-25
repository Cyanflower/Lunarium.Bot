using Lunarium.Bot.Proto.Health;
using Lunarium.Bot.Ticket.Model;
using Lunarium.Bot.Ticket.Tests.TestSupport;
using Lunarium.Bot.Ticket.TicketService;

namespace Lunarium.Bot.Ticket.Tests.TicketService;

public sealed class TicketLocalDataAndManagerTests
{
    private static TicketData CreateTicket(int id, ulong guildId = 100UL, ulong channelId = 0UL)
    {
        return new TicketData
        {
            Id = id,
            GuildId = guildId,
            ChannelId = channelId,
            TicketType = TicketType.Help,
            TicketCategory = TicketCategory.BotAndFeatureIssue,
            TicketCreator = new TicketCreator(200UL, "用户", "user"),
            Content = $"内容 {id}",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    [Fact]
    public void TicketLocalData_CrudArchiveMigrateMaxId_AndCorruptFileReportsIncident()
    {
        using var dir = new TempDirectory();
        var reporter = new RecordingTicketHealthReporter();
        var localData = new TicketLocalData(TestLoggers.Create("LocalData"), dir.Path, reporter);

        // 保存并读取活跃工单
        var t1 = CreateTicket(1);
        localData.Save(t1);
        var loaded1 = localData.Load(1);
        Assert.NotNull(loaded1);
        Assert.Equal("内容 1", loaded1.Content);
        Assert.Single(localData.LoadAllActive());

        // 移动到归档并保持幂等
        localData.MoveToArchive(1);
        localData.MoveToArchive(1);
        Assert.Empty(localData.LoadAllActive());
        Assert.NotNull(localData.Load(1));
        Assert.Contains("archive", localData.GetTicketDirectory(1));

        // 目标已存在时拒绝覆盖
        Directory.CreateDirectory(Path.Combine(localData.ActiveRoot, "ticket-00001"));
        Assert.Throws<IOException>(() => localData.MoveToArchive(1));

        // 4 位旧目录迁移为 5 位（并跳过目标已存在的条目）
        var legacyDir = Path.Combine(localData.ActiveRoot, "ticket-0009");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(Path.Combine(legacyDir, TicketLocalData.TicketFileName), "{}");
        var collisionOld = Path.Combine(localData.ActiveRoot, "ticket-0001");
        Directory.CreateDirectory(collisionOld);
        localData.MigrateLegacyDirectoryNames();
        Assert.False(Directory.Exists(legacyDir));
        Assert.True(Directory.Exists(Path.Combine(localData.ActiveRoot, "ticket-00009")));
        Assert.True(Directory.Exists(collisionOld));

        // GetMaxTicketId 同时覆盖活跃与归档
        localData.Save(CreateTicket(42));
        Assert.Equal(42, localData.GetMaxTicketId());

        // 损坏 JSON 跳过并上报 Storage Error
        var corruptPath = Path.Combine(localData.ActiveRoot, "ticket-00050", TicketLocalData.TicketFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
        File.WriteAllText(corruptPath, "{broken-json");
        var allActive = localData.LoadAllActive();
        Assert.DoesNotContain(allActive, t => t.Id == 50);
        Assert.Contains(reporter.Incidents, i =>
            i.Category == "Storage" &&
            i.Severity == IncidentSeverity.Error &&
            i.DedupeKey == "ticket-load-corrupt");
    }

    [Fact]
    public async Task TicketManager_InitializeCreateCooldownTempPermissionArchiveAndDueAutoApprove()
    {
        using var dir = new TempDirectory();
        var reporter = new RecordingTicketHealthReporter();
        var localData = new TicketLocalData(TestLoggers.Create("MgrData"), dir.Path, reporter);
        var cooldowns = new TicketCooldownStore(TestLoggers.Create("MgrCd"), localData, reporter);

        // 预置一个磁盘最大工单号 10 和一个“已写 ArchiveInfo 但仍在活跃目录”的工单 9
        var halfArchived = CreateTicket(9);
        halfArchived.ApproveInfo = new ApproveInfo(1UL, "admin", "admin", DateTimeOffset.UtcNow);
        halfArchived.CloseInfo = new CloseInfo(1UL, "admin", "admin", DateTimeOffset.UtcNow);
        halfArchived.ArchiveInfo = new ArchiveInfo(1UL, "admin", "admin", DateTimeOffset.UtcNow);
        localData.Save(halfArchived);
        localData.Save(CreateTicket(10));

        await using var manager = new TicketManager(TestLoggers.Create("Mgr"), localData, cooldowns, reporter, dir.Path);
        await manager.InitializeAsync();

        // 工单 9 应已移入归档，下一发号应从 11 开始（对账磁盘最大号 10）
        Assert.False(manager.TryGet(9, out _));
        Assert.Contains("archive", localData.GetTicketDirectory(9));
        Assert.True(manager.TryGet(10, out _));

        // 创建工单 11（带冷却）
        var creator = new TicketCreator(200UL, "Alice", "alice");
        var first = await manager.CreateTicketAsync(
            TicketType.Complaint,
            TicketCategory.CopyrightInfringement,
            creator,
            guildId: 100UL,
            content: "第一单",
            autoApproveHours: 12,
            cooldown: TimeSpan.FromHours(12));
        Assert.True(first.Success);
        Assert.Equal(11, first.Ticket!.Id);
        Assert.NotNull(first.Ticket.AutoApproveTime);

        // 冷却期内再次提交被拦截
        var blocked = await manager.CreateTicketAsync(
            TicketType.Complaint,
            TicketCategory.CopyrightInfringement,
            creator,
            guildId: 100UL,
            content: "第二单",
            autoApproveHours: 0,
            cooldown: TimeSpan.FromHours(12));
        Assert.False(blocked.Success);
        Assert.NotNull(blocked.CooldownRemaining);

        // 授予一次性临时许可后可放行 1 次，之后继续受冷却限制
        Assert.True(cooldowns.GrantTempPermission(100UL, 200UL, TimeSpan.FromHours(2), DateTimeOffset.UtcNow, out _));
        var permitted = await manager.CreateTicketAsync(
            TicketType.ApplyForStaff,
            TicketCategory.Maintainer,
            creator,
            guildId: 100UL,
            content: "许可单",
            autoApproveHours: 0,
            cooldown: TimeSpan.FromHours(12));
        Assert.True(permitted.Success);
        Assert.Equal(12, permitted.Ticket!.Id);
        Assert.Null(permitted.Ticket.AutoApproveTime);

        var blockedAgain = await manager.CreateTicketAsync(
            TicketType.Help,
            TicketCategory.Other,
            creator,
            guildId: 100UL,
            content: "再被拦",
            autoApproveHours: 1,
            cooldown: TimeSpan.FromHours(12));
        Assert.False(blockedAgain.Success);

        // SaveAsync 刷新 TryGetByChannel 索引
        first.Ticket.ChannelId = 8888UL;
        await manager.SaveAsync(first.Ticket);
        Assert.True(manager.TryGetByChannel(8888UL, out var byChannel));
        Assert.Equal(11, byChannel!.Id);

        // TryBeginTransition / EndTransition 互斥
        Assert.True(manager.TryBeginTransition(11));
        Assert.False(manager.TryBeginTransition(11));
        manager.EndTransition(11);
        Assert.True(manager.TryBeginTransition(11));
        manager.EndTransition(11);

        // GetDueAutoApprove 仅返回 Pending 且到期的工单（按时间正序）
        var dueList = manager.GetDueAutoApprove(first.Ticket.AutoApproveTime!.Value.AddMinutes(1));
        Assert.Single(dueList);
        Assert.Equal(11, dueList[0].Id);

        // ArchiveAsync 从活跃集移除，但 LoadAny 仍可加载
        first.Ticket.ApproveInfo = new ApproveInfo(1UL, "admin", "admin", DateTimeOffset.UtcNow);
        first.Ticket.CloseInfo = new CloseInfo(1UL, "admin", "admin", DateTimeOffset.UtcNow);
        first.Ticket.ArchiveInfo = new ArchiveInfo(1UL, "admin", "admin", DateTimeOffset.UtcNow);
        await manager.ArchiveAsync(first.Ticket);
        Assert.False(manager.TryGet(11, out _));
        Assert.False(manager.TryGetByChannel(8888UL, out _));
        Assert.NotNull(manager.LoadAny(11));
    }
}
