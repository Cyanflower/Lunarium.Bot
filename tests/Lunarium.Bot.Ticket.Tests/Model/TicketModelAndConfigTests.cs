using System.Text.Json;

using Discord;

using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Ticket.Component;
using Lunarium.Bot.Ticket.Model;

namespace Lunarium.Bot.Ticket.Tests.Model;

public sealed class TicketModelAndConfigTests
{
    private static TicketData CreateTicket(int id = 1, TicketType type = TicketType.Complaint, TicketCategory category = TicketCategory.CopyrightInfringement)
    {
        return new TicketData
        {
            Id = id,
            GuildId = 100000000000000001UL,
            TicketType = type,
            TicketCategory = category,
            TicketCreator = new TicketCreator(100000000000000002UL, "测试用户", "tester"),
            Content = "举报有人未经授权二传作品",
            CreatedAt = new DateTimeOffset(2026, 12, 25, 1, 0, 0, TimeSpan.Zero),
            LastUpdatedAt = new DateTimeOffset(2026, 12, 25, 1, 0, 0, TimeSpan.Zero),
            AutoApproveTime = new DateTimeOffset(2026, 12, 25, 13, 0, 0, TimeSpan.Zero),
        };
    }

    [Fact]
    public void TicketData_StatusTransitions_FormatId_AndEnumDescriptions()
    {
        var ticket = CreateTicket(7);
        Assert.Equal("Ticket-00007", ticket.ToString());
        Assert.Equal("Ticket-00042", TicketData.FormatId(42));
        Assert.Equal(TicketStatus.Pending, ticket.Status);

        ticket.ApproveInfo = new ApproveInfo(10UL, "管理", "admin", DateTimeOffset.UtcNow);
        Assert.Equal(TicketStatus.Open, ticket.Status);

        ticket.CloseInfo = new CloseInfo(10UL, "管理", "admin", DateTimeOffset.UtcNow);
        Assert.Equal(TicketStatus.Closed, ticket.Status);

        ticket.ArchiveInfo = new ArchiveInfo(10UL, "管理", "admin", DateTimeOffset.UtcNow);
        Assert.Equal(TicketStatus.Archived, ticket.Status);

        var rejected = CreateTicket(8);
        rejected.RejectInfo = new RejectInfo(10UL, "管理", "admin", DateTimeOffset.UtcNow, "测试误发");
        Assert.Equal(TicketStatus.Rejected, rejected.Status);

        foreach (var type in Enum.GetValues<TicketType>())
        {
            Assert.False(string.IsNullOrWhiteSpace(type.Describe()));
        }

        foreach (var category in Enum.GetValues<TicketCategory>())
        {
            Assert.False(string.IsNullOrWhiteSpace(category.Describe()));
        }
    }

    [Fact]
    public async Task TicketId_Next_IsThreadSafeAndMonotonic()
    {
        var idGenerator = new TicketId { LastTicketId = 10 };
        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(idGenerator.Next)));
        Assert.Equal(Enumerable.Range(11, 64), results.OrderBy(x => x));
        Assert.Equal(74, idGenerator.LastTicketId);
    }

    [Fact]
    public void TicketConfigLimits_EnforcesInclusiveBoundaries()
    {
        Assert.False(TicketConfigLimits.IsValidTicketCd(TicketConfigLimits.TicketCdInclusiveMin - 1));
        Assert.True(TicketConfigLimits.IsValidTicketCd(TicketConfigLimits.TicketCdInclusiveMin));
        Assert.True(TicketConfigLimits.IsValidTicketCd(TicketConfigLimits.TicketCdInclusiveMax));
        Assert.False(TicketConfigLimits.IsValidTicketCd(TicketConfigLimits.TicketCdInclusiveMax + 1));

        Assert.False(TicketConfigLimits.IsValidAutoApproveHours(TicketConfigLimits.AutoApproveHoursInclusiveMin - 1));
        Assert.True(TicketConfigLimits.IsValidAutoApproveHours(TicketConfigLimits.AutoApproveHoursInclusiveMin));
        Assert.True(TicketConfigLimits.IsValidAutoApproveHours(TicketConfigLimits.AutoApproveHoursInclusiveMax));
        Assert.False(TicketConfigLimits.IsValidAutoApproveHours(TicketConfigLimits.AutoApproveHoursInclusiveMax + 1));

        Assert.False(TicketConfigLimits.IsValidSootheDelayMinutes(TicketConfigLimits.SootheDelayMinutesInclusiveMin - 1));
        Assert.True(TicketConfigLimits.IsValidSootheDelayMinutes(TicketConfigLimits.SootheDelayMinutesInclusiveMin));
        Assert.True(TicketConfigLimits.IsValidSootheDelayMinutes(TicketConfigLimits.SootheDelayMinutesInclusiveMax));
        Assert.False(TicketConfigLimits.IsValidSootheDelayMinutes(TicketConfigLimits.SootheDelayMinutesInclusiveMax + 1));

        Assert.False(TicketConfigLimits.IsValidArchiveCountdown(TicketConfigLimits.ArchiveCountdownInclusiveMin - 1));
        Assert.True(TicketConfigLimits.IsValidArchiveCountdown(TicketConfigLimits.ArchiveCountdownInclusiveMin));
        Assert.True(TicketConfigLimits.IsValidArchiveCountdown(TicketConfigLimits.ArchiveCountdownInclusiveMax));
        Assert.False(TicketConfigLimits.IsValidArchiveCountdown(TicketConfigLimits.ArchiveCountdownInclusiveMax + 1));

        Assert.False(TicketConfigLimits.IsValidTempPermissionHours(TicketConfigLimits.TempPermissionHoursInclusiveMin - 1));
        Assert.True(TicketConfigLimits.IsValidTempPermissionHours(TicketConfigLimits.TempPermissionHoursInclusiveMin));
        Assert.True(TicketConfigLimits.IsValidTempPermissionHours(TicketConfigLimits.TempPermissionHoursInclusiveMax));
        Assert.False(TicketConfigLimits.IsValidTempPermissionHours(TicketConfigLimits.TempPermissionHoursInclusiveMax + 1));
    }

    [Fact]
    public void GuildConfig_ValidationAndDeepCopy_WorkAsExpected()
    {
        var valid = new GuildConfig
        {
            AllowManageTicketAdminRoleIds = [100000000000000010UL],
            AllowTicketRoleIds = [100000000000000020UL],
            EntryPaneChannel = 100000000000000030UL,
            NotifierChannel = 100000000000000040UL,
            TicketLogChannel = 100000000000000045UL,
            TicketCategory = 100000000000000050UL,
            EnableTicketCd = true,
            TicketCd = 12,
            AutoApproveHours = 12,
            EnableAutoSoothe = true,
            SootheDelayMinutes = 120,
            ArchiveDeleteCountdownSeconds = 60,
            EntryPaneMessageId = 999UL,
        };
        Assert.Empty(ConfigLoader<GuildConfig>.Validate(valid));

        var copy = valid.GetDeepCopy();
        copy.AllowManageTicketAdminRoleIds.Add(100000000000000099UL);
        copy.AllowTicketRoleIds.Clear();
        Assert.Single(valid.AllowManageTicketAdminRoleIds);
        Assert.Single(valid.AllowTicketRoleIds);
        Assert.Equal(999UL, copy.EntryPaneMessageId);

        // 关闭冷却和安抚后，0 值不应触发范围错误
        var disabled = valid.GetDeepCopy();
        disabled.EnableTicketCd = false;
        disabled.TicketCd = 0;
        disabled.EnableAutoSoothe = false;
        disabled.SootheDelayMinutes = 0;
        Assert.Empty(ConfigLoader<GuildConfig>.Validate(disabled));

        // 启用状态下的越界值与 0 ID 列表元素必须被拒绝
        var invalid = valid.GetDeepCopy();
        invalid.TicketCd = 0;
        invalid.AutoApproveHours = -1;
        invalid.SootheDelayMinutes = 2;
        invalid.ArchiveDeleteCountdownSeconds = 1;
        invalid.AllowManageTicketAdminRoleIds = [0UL];
        var errors = ConfigLoader<GuildConfig>.Validate(invalid);
        Assert.True(errors.Count >= 5);
    }

    [Fact]
    public void AppsettingsTemplate_DeserializesStrictlyAndValidatesCleanly()
    {
        var templatePath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "appsettings.template.json"));
        Assert.True(File.Exists(templatePath), $"未找到模板文件: {templatePath}");

        var json = File.ReadAllText(templatePath);
        var config = JsonSerializer.Deserialize<TicketConfig>(json, JsonConfigOptions.Read);
        Assert.NotNull(config);
        Assert.False(config.HealthConfig.Enabled);
        Assert.False(string.IsNullOrWhiteSpace(config.HealthConfig.AuthTokenFile));
        Assert.Empty(ConfigLoader<TicketConfig>.Validate(config));
    }

    [Fact]
    public void ComponentTemplates_RenderExpectedStructureForAllStates()
    {
        var ticket = CreateTicket(12);
        var suggestion = new LLMSuggestion
        {
            Suggestion = "拒绝 - 无有效内容",
            Emoji = "⛔️",
            RejectReason = "请补充具体事由后重试",
        };

        var dashboard = ComponentTemplate.DashboardMessage.ToComponent();
        Assert.NotEmpty(dashboard.Components);

        var pending = ComponentTemplate.PendingAuditMessage.ToComponent(
            ticket.Id,
            ticket.TicketType,
            ticket.TicketCategory,
            ticket.TicketCreator.UserId,
            ticket.Content,
            ticket.AutoApproveTime,
            suggestion);
        var pendingContainer = Assert.Single(pending.Components.OfType<ContainerComponent>());
        Assert.Equal(Color.Blue, pendingContainer.AccentColor);
        var pendingButtons = pendingContainer.Components.OfType<ActionRowComponent>()
            .SelectMany(r => r.Components.OfType<ButtonComponent>())
            .ToList();
        Assert.Equal(3, pendingButtons.Count);

        var approved = ComponentTemplate.ApprovedAuditMessage.ToComponent(
            ticket.Id,
            ticket.TicketType,
            ticket.TicketCategory,
            ticket.TicketCreator.UserId,
            ticket.Content,
            approverId: 0UL,
            channelId: 500UL,
            ticket.AutoApproveTime,
            suggestion: null,
            isAutoApprove: true);
        Assert.Equal(Color.Green, Assert.Single(approved.Components.OfType<ContainerComponent>()).AccentColor);

        var rejected = ComponentTemplate.RejectedAuditMessage.ToComponent(
            ticket.Id,
            ticket.TicketType,
            ticket.TicketCategory,
            ticket.TicketCreator.UserId,
            ticket.Content,
            approverId: 100UL,
            reason: "测试消息",
            suggestion);
        Assert.Equal(Color.Red, Assert.Single(rejected.Components.OfType<ContainerComponent>()).AccentColor);

        var startOpen = ComponentTemplate.StartMessage.ToComponent(ticket.Id, ticket.TicketCreator.UserId, ticket.Content, isClosed: false);
        var openBtn = Assert.Single(Assert.Single(startOpen.Components.OfType<ContainerComponent>())
            .Components.OfType<ActionRowComponent>()
            .SelectMany(r => r.Components.OfType<ButtonComponent>()));
        Assert.False(openBtn.IsDisabled);

        var startClosed = ComponentTemplate.StartMessage.ToComponent(ticket.Id, ticket.TicketCreator.UserId, ticket.Content, isClosed: true);
        var closedBtn = Assert.Single(Assert.Single(startClosed.Components.OfType<ContainerComponent>())
            .Components.OfType<ActionRowComponent>()
            .SelectMany(r => r.Components.OfType<ButtonComponent>()));
        Assert.True(closedBtn.IsDisabled);

        var closeNotice = ComponentTemplate.CloseNotice.ToArchiveComponents(ticket.Id);
        Assert.Equal(2, Assert.Single(closeNotice.Components.OfType<ActionRowComponent>()).Components.Count);

        var statusEmbed = ComponentTemplate.TicketStatusMessage.ToEmbed(ticket);
        Assert.Contains("Ticket-00012", statusEmbed.Title + statusEmbed.Description);

        var sootheEmbed = ComponentTemplate.SootheNoticeMessage.ToEmbed(ticket);
        Assert.False(string.IsNullOrWhiteSpace(sootheEmbed.Description));
    }
}
