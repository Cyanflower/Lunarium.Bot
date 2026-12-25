using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Proto.Health;
using Lunarium.Bot.Ticket.Model;
using Lunarium.Bot.Ticket.Tests.TestSupport;
using Lunarium.Bot.Ticket.TicketService;

namespace Lunarium.Bot.Ticket.Tests.TicketService;

public sealed class TicketSuggestionAndSootheTests
{
    private sealed class FakeAiClient : IAiClient
    {
        public bool IsAvailable { get; set; } = true;
        public Func<AiCompletionRequest, CancellationToken, Task<AiCompletion>> Handler { get; set; } =
            (_, _) => Task.FromResult(new AiCompletion
            {
                Text = """{"Suggestion":"通过 - 核实截图","Emoji":"✅","RejectReason":"   "}""",
                Structured = System.Text.Json.JsonDocument.Parse("""{"Suggestion":"通过 - 核实截图","Emoji":"✅","RejectReason":"   "}""").RootElement.Clone(),
                Usage = new AiUsage { InputTokens = 10, OutputTokens = 10 },
                Model = "fake-model",
            });

        public Task<AiCompletion> CompleteAsync(AiCompletionRequest request, CancellationToken cancellationToken = default)
            => Handler(request, cancellationToken);
    }

    private static ConfigLoader<TicketConfig> CreateConfigLoader(TempDirectory dir, bool aiEnabled = true, int timeoutSeconds = 5)
    {
        var path = dir.WriteFile("appsettings.json", $$"""
            {
              "DeployerConfig": {
                "DeployerIds": [100000000000000001],
                "PrimaryMaintainerId": 100000000000000001,
                "LogChannelId": 0,
                "AllowModifyByInteraction": false
              },
              "HealthConfig": { "Enabled": false, "Host": "127.0.0.1", "Port": 52000 },
              "AiConfig": {
                "Enabled": {{aiEnabled.ToString().ToLowerInvariant()}},
                "BaseUrl": "https://api.deepseek.com",
                "DefaultModel": "deepseek-flash",
                "ReasoningEffort": "None",
                "RequestTimeoutSeconds": {{timeoutSeconds}},
                "MaxRetries": 0
              },
              "RpcConfig": { "Local": null, "Remote": {} },
              "GuildConfigs": {}
            }
            """);
        return new ConfigLoader<TicketConfig>(TestLoggers.Create("TicketCfg"), path);
    }

    private static TicketData CreateTicket(bool isAutoApprove = true, DateTimeOffset? approvedAt = null)
    {
        var t = new TicketData
        {
            Id = 5,
            GuildId = 100UL,
            TicketType = TicketType.Complaint,
            TicketCategory = TicketCategory.OtherViolation,
            TicketCreator = new TicketCreator(200UL, "小明", "xiaoming"),
            Content = "测试内容",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-3),
            LastUpdatedAt = DateTimeOffset.UtcNow,
            IsAutoApprove = isAutoApprove,
        };

        if (approvedAt is { } at)
        {
            t.ApproveInfo = new ApproveInfo(0UL, "系统", "system", at);
        }

        return t;
    }

    [Fact]
    public void TicketSootheService_ShouldProcess_CoversAllBranchCombinations()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var cfg = new GuildConfig { EnableAutoSoothe = true, SootheDelayMinutes = 60 };

        // 非自动通过 -> false
        Assert.False(TicketSootheService.ShouldProcess(CreateTicket(isAutoApprove: false, approvedAt: now.AddHours(-2)), cfg, now));

        // 未到 Open 状态（Pending 或 Closed） -> false
        Assert.False(TicketSootheService.ShouldProcess(CreateTicket(isAutoApprove: true, approvedAt: null), cfg, now));
        var closed = CreateTicket(isAutoApprove: true, approvedAt: now.AddHours(-2));
        closed.CloseInfo = new CloseInfo(1UL, "admin", "admin", now);
        Assert.False(TicketSootheService.ShouldProcess(closed, cfg, now));

        // 关闭安抚开关 -> false
        Assert.False(TicketSootheService.ShouldProcess(
            CreateTicket(isAutoApprove: true, approvedAt: now.AddHours(-2)),
            new GuildConfig { EnableAutoSoothe = false, SootheDelayMinutes = 60 },
            now));

        // 未到延迟时间 -> false；到达延迟时间 -> true
        Assert.False(TicketSootheService.ShouldProcess(CreateTicket(isAutoApprove: true, approvedAt: now.AddMinutes(-59)), cfg, now));
        Assert.True(TicketSootheService.ShouldProcess(CreateTicket(isAutoApprove: true, approvedAt: now.AddMinutes(-60)), cfg, now));

        // 已检查且跳过（MessageId = 0） -> false
        var skipped = CreateTicket(isAutoApprove: true, approvedAt: now.AddHours(-2));
        skipped.SootheInfo = new SootheInfo { CheckedAt = now, MessageId = 0 };
        Assert.False(TicketSootheService.ShouldProcess(skipped, cfg, now));

        // 安抚已发但通知未完成 -> true（重启补发）
        var pendingNotify = CreateTicket(isAutoApprove: true, approvedAt: now.AddHours(-2));
        pendingNotify.SootheInfo = new SootheInfo { CheckedAt = now, MessageId = 999UL, NotifiedAt = null };
        Assert.True(TicketSootheService.ShouldProcess(pendingNotify, cfg, now));

        // 通知已完成 -> false
        pendingNotify.SootheInfo.NotifiedAt = now;
        Assert.False(TicketSootheService.ShouldProcess(pendingNotify, cfg, now));
    }

    [Fact]
    public async Task TicketSuggestionService_ClassifiesAiIncidents_NormalizesRejectReason_AndResolvesOnSuccess()
    {
        using var dir = new TempDirectory();
        var reporter = new RecordingTicketHealthReporter();
        var fakeAi = new FakeAiClient();
        var ticket = CreateTicket();

        // 1. 关闭 AI 配置或 Key 不可用时返回 null 且不上报故障
        var disabledService = new TicketSuggestionService(TestLoggers.Create("AiOff"), CreateConfigLoader(dir, aiEnabled: false), fakeAi, reporter);
        Assert.Null(await disabledService.SuggestAsync(ticket));
        Assert.Empty(reporter.Incidents);

        var enabledCfg = CreateConfigLoader(dir, aiEnabled: true, timeoutSeconds: 1);
        fakeAi.IsAvailable = false;
        var service = new TicketSuggestionService(TestLoggers.Create("AiOn"), enabledCfg, fakeAi, reporter);
        Assert.Null(await service.SuggestAsync(ticket));
        Assert.Empty(reporter.Incidents);

        // 2. 鉴权失败 -> Error (ai-auth)
        fakeAi.IsAvailable = true;
        fakeAi.Handler = (_, _) => throw new AiAuthenticationException("bad key", null);
        Assert.Null(await service.SuggestAsync(ticket));
        Assert.Contains(reporter.Incidents, i => i.Category == "AI" && i.Severity == IncidentSeverity.Error && i.DedupeKey == "ai-auth");

        // 3. 余额不足 -> Error (ai-balance)
        fakeAi.Handler = (_, _) => throw new AiInsufficientBalanceException("no balance", null);
        Assert.Null(await service.SuggestAsync(ticket));
        Assert.Contains(reporter.Incidents, i => i.Category == "AI" && i.Severity == IncidentSeverity.Error && i.DedupeKey == "ai-balance");

        // 4. 限流 / 瞬时错误 / 超时 -> Warning (ai-transient)
        fakeAi.Handler = (_, _) => throw new AiRateLimitedException("429", null);
        Assert.Null(await service.SuggestAsync(ticket));
        fakeAi.Handler = (_, _) => throw new AiTransientException("503");
        Assert.Null(await service.SuggestAsync(ticket));
        fakeAi.Handler = async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            throw new InvalidOperationException("unreachable");
        };
        Assert.Null(await service.SuggestAsync(ticket));
        Assert.Equal(3, reporter.Incidents.Count(i => i.Category == "AI" && i.Severity == IncidentSeverity.Warning && i.DedupeKey == "ai-transient"));

        // 5. AiNotConfiguredException 不上报故障
        var beforeNotCfg = reporter.Incidents.Count;
        fakeAi.Handler = (_, _) => throw new AiNotConfiguredException("missing");
        Assert.Null(await service.SuggestAsync(ticket));
        Assert.Equal(beforeNotCfg, reporter.Incidents.Count);

        // 6. 恢复成功：空白 RejectReason 归一化为 null，并自动 resolve 上述 3 个活跃 AI Key
        fakeAi.Handler = (_, _) => Task.FromResult(new AiCompletion
        {
            Text = """{"Suggestion":"通过 - 核实截图","Emoji":"✅","RejectReason":"   "}""",
            Structured = System.Text.Json.JsonDocument.Parse("""{"Suggestion":"通过 - 核实截图","Emoji":"✅","RejectReason":"   "}""").RootElement.Clone(),
            Usage = new AiUsage { InputTokens = 10, OutputTokens = 10 },
            Model = "fake-model",
        });
        var result = await service.SuggestAsync(ticket);
        Assert.NotNull(result);
        Assert.Null(result.RejectReason);
        Assert.Equal(["ai-auth", "ai-balance", "ai-transient"], reporter.Resolves.Select(r => r.DedupeKey).OrderBy(k => k).ToArray());
    }

    [Fact]
    public void TicketCardService_BuildAuditContent_HandlesSecondaryContent()
    {
        var baseTicket = CreateTicket();
        Assert.Equal("测试内容", TicketCardService.BuildAuditContent(baseTicket));

        var withSecondary = new TicketData
        {
            Id = 6,
            GuildId = 100UL,
            TicketType = TicketType.Help,
            TicketCategory = TicketCategory.PostAndPermission,
            TicketCreator = new TicketCreator(200UL, "小红", "xiaohong"),
            Content = "无法解锁帖子",
            SecondaryContent = "https://discord.com/channels/1/2",
            CreatedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };
        Assert.Equal("无法解锁帖子\n\n> 📎 相关链接：https://discord.com/channels/1/2", TicketCardService.BuildAuditContent(withSecondary));
    }
}
