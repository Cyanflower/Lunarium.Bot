using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Discord;
using Lunarium.Bot.AI;
using Lunarium.Bot.AI.Interaction;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Moderation.AppInteraction;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Common.Storage;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class MaintainAiKeyTests
{
    private const ulong GuildId = 10001;
    private const ulong ForumId = 20001;

    [Fact]
    public async Task StaffGuard_ValidateMaintainerAsync_AllowsDeployerAndMaintainer_RejectsStrangerEvenWithoutGuild()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var configLoader = CreateConfigLoader(dir, logger, deployerIds: [1001UL], maintainerId: 1002UL);

            // 部署者：允许（即使 Guild 为 null / 状态频道跨服）
            var deployerResult = await StaffGuard.ValidateMaintainerAsync(new StubInteractionContext(CreateFakeUser(1001UL)), configLoader);
            Assert.Null(deployerResult);

            // 维护者：允许
            var maintainerResult = await StaffGuard.ValidateMaintainerAsync(new StubInteractionContext(CreateFakeUser(1002UL)), configLoader);
            Assert.Null(maintainerResult);

            // 非维护者/普通成员：必须被 RequireMaintainer 拒绝（防止 MaintainerBypass 单独使用失效）
            var strangerResult = await StaffGuard.ValidateMaintainerAsync(new StubInteractionContext(CreateFakeUser(9999UL)), configLoader);
            Assert.NotNull(strangerResult);
            var strangerText = CollectAllTextDisplays(strangerResult);
            Assert.Contains("鉴权失败", strangerText);
            Assert.Contains("维护者", strangerText);

            // User 为 null：必须拒绝
            var nullUserResult = await StaffGuard.ValidateMaintainerAsync(new StubInteractionContext(null), configLoader);
            Assert.NotNull(nullUserResult);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void AiMaintenanceModule_StatusCardAndFormatters_ReflectKeySourceWithoutLeakingSecrets()
    {
        Assert.Equal("ai:key:entry", (string)AiMaintenanceIds.KeyEntryButtonCustomId);
        Assert.Equal(AiMaintenanceIds.KeyEntryButtonCustomIdString, (string)AiMaintenanceIds.KeyEntryButtonCustomId);

        const string fakeSecret = "sk-top-secret-never-echo-987654";
        var aiConfig = new AiConfig
        {
            Enabled = true,
            DefaultModel = "deepseek-flash",
            ReasoningEffort = "Low",
            ApiKeyFile = "/tmp/non-existent-secret",
            ApiKeyEnvironmentVariable = "DEEPSEEK_API_KEY",
            RequestTimeoutSeconds = 300,
        };

        // 1. 显式配置 ApiKey：显示来源但不回显密钥本身
        var explicitCard = AiMaintenanceModule.BuildStatusCard(aiConfig, AiKeySource.ExplicitOption, hasReadableFileKey: false, hasEnvKey: false);
        var explicitText = CollectAllTextDisplays(explicitCard);
        Assert.Contains("显式配置", explicitText);
        Assert.Contains("正常启用", explicitText);
        Assert.DoesNotContain(fakeSecret, explicitText);

        // 2. 运行期覆盖（存在密钥文件回落）
        var runtimeFileCard = AiMaintenanceModule.BuildStatusCard(aiConfig, AiKeySource.Runtime, hasReadableFileKey: true, hasEnvKey: false);
        var runtimeFileText = CollectAllTextDisplays(runtimeFileCard);
        Assert.Contains("运行期已覆盖", runtimeFileText);
        Assert.Contains("AiConfig.ApiKeyFile", runtimeFileText);

        // 3. 运行期覆盖（存在环境变量回落）
        var runtimeEnvCard = AiMaintenanceModule.BuildStatusCard(aiConfig, AiKeySource.Runtime, hasReadableFileKey: false, hasEnvKey: true);
        var runtimeEnvText = CollectAllTextDisplays(runtimeEnvCard);
        Assert.Contains("运行期已覆盖", runtimeEnvText);
        Assert.Contains("回落到环境变量 `DEEPSEEK_API_KEY`", runtimeEnvText);

        // 4. 运行期设置（无回落）
        var runtimeOnlyCard = AiMaintenanceModule.BuildStatusCard(aiConfig, AiKeySource.Runtime, hasReadableFileKey: false, hasEnvKey: false);
        var runtimeOnlyText = CollectAllTextDisplays(runtimeOnlyCard);
        Assert.Contains("运行期已设置", runtimeOnlyText);
        Assert.Contains("未检测到可读密钥文件或环境变量", runtimeOnlyText);

        // 5. 密钥文件生效
        var fileCard = AiMaintenanceModule.BuildStatusCard(aiConfig, AiKeySource.SecretFile, hasReadableFileKey: true, hasEnvKey: false);
        var fileText = CollectAllTextDisplays(fileCard);
        Assert.Contains("密钥文件", fileText);
        Assert.Contains("正常启用", fileText);

        // 6. 仅环境变量
        var envCard = AiMaintenanceModule.BuildStatusCard(aiConfig, AiKeySource.EnvironmentVariable, hasReadableFileKey: false, hasEnvKey: true);
        var envText = CollectAllTextDisplays(envCard);
        Assert.Contains("环境变量 `DEEPSEEK_API_KEY`", envText);
        Assert.Contains("正常启用", envText);

        // 7. 未配置密钥
        var missingCard = AiMaintenanceModule.BuildStatusCard(aiConfig, AiKeySource.None, hasReadableFileKey: false, hasEnvKey: false);
        var missingText = CollectAllTextDisplays(missingCard);
        Assert.Contains("未配置", missingText);
        Assert.Contains("自动降级", missingText);

        // 8. 配置中主动关闭 AiConfig.Enabled
        var disabledAiConfig = new AiConfig { Enabled = false, DefaultModel = "deepseek-flash", ReasoningEffort = "Low" };
        var disabledCard = AiMaintenanceModule.BuildStatusCard(disabledAiConfig, AiKeySource.SecretFile, hasReadableFileKey: true, hasEnvKey: false);
        var disabledText = CollectAllTextDisplays(disabledCard);
        Assert.Contains("已关闭", disabledText);
        Assert.Contains("跳过/降级", disabledText);

        // 9. 设置 / 清除回执文案覆盖
        Assert.DoesNotContain("AiConfig.Enabled = false", AiMaintenanceModule.FormatSetKeySuccessMessage(32, aiEnabled: true));
        Assert.Contains("AiConfig.Enabled = false", AiMaintenanceModule.FormatSetKeySuccessMessage(32, aiEnabled: false));
        Assert.Contains("已回落至密钥文件", AiMaintenanceModule.FormatClearKeyResult(hadRuntimeKey: true, AiKeySource.SecretFile));
        Assert.Contains("已回落至环境变量", AiMaintenanceModule.FormatClearKeyResult(hadRuntimeKey: true, AiKeySource.EnvironmentVariable));
        Assert.Contains("自动降级", AiMaintenanceModule.FormatClearKeyResult(hadRuntimeKey: true, AiKeySource.None));
        Assert.Contains("当前使用环境变量", AiMaintenanceModule.FormatClearKeyResult(hadRuntimeKey: false, AiKeySource.EnvironmentVariable));
        Assert.Contains("未检测到可用密钥文件或环境变量", AiMaintenanceModule.FormatClearKeyResult(hadRuntimeKey: false, AiKeySource.None));
    }

    [Fact]
    public async Task ModerationTriageService_RuntimeKeyToggle_SwitchesAvailabilityAndFallbackImmediately()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var configLoader = CreateConfigLoader(dir, logger, deployerIds: [1001UL], maintainerId: 1002UL);
            var httpHandler = new RecordingResponsesHandler();

            var services = new ServiceCollection();
            services.AddSingleton(logger);
            services.AddLunariumAi(options =>
            {
                options.ApiKey = null;
                options.ApiKeyEnvironmentVariable = $"LUNARIUM_MOD_TEST_UNUSED_{Guid.NewGuid():N}";
                options.MaxRetries = 0;
            });
            services.AddHttpClient(AI.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => httpHandler);

            await using var provider = services.BuildServiceProvider();
            var configurator = provider.GetRequiredService<IAiKeyConfigurator>();
            var runner = provider.GetRequiredService<IAiAgentRunner>();

            await using var msgStore = new DocumentStore<MessageWindowDocument>(
                "KeyToggleMsg",
                ModerationJsonContext.Relaxed.MessageWindowDocument,
                _ => { },
                true,
                dir);
            await using var ledgerStore = new DocumentStore<ViolationLedgerDocument>(
                "KeyToggleLedger",
                ModerationJsonContext.Relaxed.ViolationLedgerDocument,
                _ => { },
                true,
                dir);
            await using var cache = new ForumMessageCache(logger, msgStore);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);

            var triage = new ModerationTriageService(logger, configLoader, runner, cache, ledger);
            var trigger = MakeSampleTrigger();

            // 1. 初始无 Key：不可用且自动降级转人工（不发 HTTP）
            Assert.False(configurator.HasRuntimeKey);
            Assert.False(runner.IsAvailable);
            var fallbackBefore = await triage.EvaluateAsync(trigger, cleanResetDays: 7, CancellationToken.None);
            Assert.True(fallbackBefore.ShouldEscalate);
            Assert.True(fallbackBefore.Snapshot.AiFallback);
            Assert.Contains("未配置 AI API Key", fallbackBefore.Snapshot.FallbackReason);
            Assert.Equal(0, httpHandler.CallCount);

            // 2. 运行期注入 Key：立即生效并携带 Bearer 请求
            configurator.SetApiKey("sk-runtime-live-test");
            Assert.True(configurator.HasRuntimeKey);
            Assert.True(runner.IsAvailable);

            var onlineOutcome = await triage.EvaluateAsync(trigger, cleanResetDays: 7, CancellationToken.None);
            Assert.True(onlineOutcome.ShouldEscalate);
            Assert.False(onlineOutcome.Snapshot.AiFallback);
            Assert.Equal(TriageDecision.Escalate, onlineOutcome.Snapshot.Decision);
            Assert.Equal(1, httpHandler.CallCount);
            Assert.Equal("Bearer sk-runtime-live-test", httpHandler.LastAuthorizationHeader);

            // 3. 运行期清除 Key：立即失效并恢复降级
            configurator.SetApiKey(null);
            Assert.False(configurator.HasRuntimeKey);
            Assert.False(runner.IsAvailable);

            var fallbackAfter = await triage.EvaluateAsync(trigger, cleanResetDays: 7, CancellationToken.None);
            Assert.True(fallbackAfter.ShouldEscalate);
            Assert.True(fallbackAfter.Snapshot.AiFallback);
            Assert.Equal(1, httpHandler.CallCount);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    private static DetectionTrigger MakeSampleTrigger() => new()
    {
        GuildId = GuildId,
        UserId = 555,
        UserDisplayName = "SpamUser",
        IsOpViolation = false,
        MatchedRules = [ModerationRuleKind.NonOpCrossThreadSweep],
        Summary = "10 分钟内跨 4 帖扫楼",
        InvolvedThreadIds = [2001UL],
        EvidenceMessageIds = [3001UL],
        TriggerThreadId = 2001UL,
        TriggerMessageId = 3001UL,
        DetectedAt = DateTimeOffset.UtcNow,
    };

    private static ConfigLoader<ModerationConfig> CreateConfigLoader(
        string dir,
        ILogger logger,
        IReadOnlyList<ulong> deployerIds,
        ulong maintainerId)
    {
        var path = Path.Combine(dir, "appsettings.json");
        var cfg = new ModerationConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [.. deployerIds],
                PrimaryMaintainerId = maintainerId,
                LogChannelId = 900001UL,
            },
            AiConfig = new AiConfig
            {
                Enabled = true,
                DefaultModel = "deepseek-flash",
                ReasoningEffort = "Low",
            },
            GuildConfigs = new Dictionary<ulong, GuildConfig>
            {
                [GuildId] = new()
                {
                    MonitorForumChannelIds = [ForumId],
                    StaffRoleIds = [30001UL],
                    ReviewChannelId = 40001UL,
                    AuditLogChannelId = 40002UL,
                    PublicityChannelId = 40003UL,
                },
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        return new ConfigLoader<ModerationConfig>(logger, path);
    }

    private static IUser CreateFakeUser(ulong id)
    {
        var proxy = DispatchProxy.Create<IUser, FakeUserProxy>();
        ((FakeUserProxy)(object)proxy).UserId = id;
        return proxy;
    }

    private static string CollectAllTextDisplays(MessageComponent component)
    {
        var texts = new List<string>();
        Walk(component.Components, texts);
        return string.Join("\n", texts);
    }

    private static void Walk(IEnumerable<IMessageComponent> components, List<string> sink)
    {
        foreach (var item in components)
        {
            switch (item)
            {
                case TextDisplayComponent td:
                    sink.Add(td.Content);
                    break;
                case ContainerComponent container:
                    Walk(container.Components, sink);
                    break;
                case SectionComponent section:
                    Walk(section.Components, sink);
                    break;
            }
        }
    }

    private static ILogger CreateLogger() =>
        new LoggerBuilder().SetLoggerName($"MaintainTest-{Guid.NewGuid():N}").Build();

    private static async Task DisposeLoggerAsync(ILogger logger)
    {
        if (logger is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-mod-maintain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // 测试清理忽略文件锁
        }
    }

    private sealed class StubInteractionContext(IUser? user) : IInteractionContext
    {
        public IDiscordClient Client => null!;
        public IGuild Guild => null!;
        public IMessageChannel Channel => null!;
        public IUser User => user!;
        public IDiscordInteraction Interaction => null!;
    }

    private class FakeUserProxy : DispatchProxy
    {
        public ulong UserId { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_Id")
            {
                return UserId;
            }

            return targetMethod?.ReturnType.IsValueType == true
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    private sealed class RecordingResponsesHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public string? LastAuthorizationHeader { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastAuthorizationHeader = request.Headers.Authorization?.ToString();

            var verdictJson = """{"decision":"Escalate","confidence":"High","summary":"确认跨帖扫楼刷屏","anti_evasion_suspected":false,"involved_thread_ids":[2001],"key_evidence_message_ids":[3001]}""";
            var responseBody = $$"""
            {
              "id": "resp_runtime_key_test",
              "status": "completed",
              "model": "deepseek-flash",
              "output": [
                {
                  "type": "message",
                  "role": "assistant",
                  "content": [
                    {
                      "type": "output_text",
                      "text": {{JsonSerializer.Serialize(verdictJson)}}
                    }
                  ]
                }
              ],
              "usage": {
                "input_tokens": 120,
                "output_tokens": 45
              }
            }
            """;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            });
        }
    }
}
