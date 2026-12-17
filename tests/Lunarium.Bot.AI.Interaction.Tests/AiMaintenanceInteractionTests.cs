using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.AI.Interaction.Tests;

public sealed class AiMaintenanceInteractionTests
{
    private const ulong DeployerUserId = 1001UL;
    private const ulong PrimaryMaintainerUserId = 1002UL;
    private const ulong StrangerUserId = 9999UL;

    [Fact]
    public void AiConfigEditorSession_DraftIsolationResetRenderingAndReadOnlyPreview_HideKeyFilePath()
    {
        const string secretPath = "/home/secret-user/.secret/Bot/DEEPSEEK_API_KEY";
        var original = new AiConfig
        {
            Enabled = true,
            BaseUrl = "https://proxy.example.com",
            DefaultModel = "deepseek-reasoner",
            ReasoningEffort = "High",
            ApiKeyFile = secretPath,
            ApiKeyEnvironmentVariable = "CUSTOM_AI_KEY",
            RequestTimeoutSeconds = 180,
            MaxRetries = 4,
        };

        var context = new AiConfigEditorContext(original, AiKeySource.SecretFile, AllowModify: true);
        var session = context.CreateSession($"{DeployerUserId}|aicfg12345", DateTimeOffset.UtcNow.AddHours(1));

        // 1. 活跃态面板：组件数合法，且绝不泄露 ApiKeyFile 磁盘绝对路径
        var activeRendered = session.Render();
        var activeCount = CountAllComponents(activeRendered);
        Assert.True(activeCount <= 40, $"Component count {activeCount} exceeded limit");
        Assert.Equal(14, activeCount);

        var activeText = CollectAllTextDisplays(activeRendered);
        Assert.Contains("https://proxy.example.com", activeText);
        Assert.Contains("deepseek-reasoner", activeText);
        Assert.Contains("已配置", activeText);
        Assert.DoesNotContain(secretPath, activeText);

        var activeButtons = CollectButtons(activeRendered);
        Assert.Equal(5, activeButtons.Count);
        Assert.All(activeButtons, btn =>
        {
            Assert.False(btn.IsDisabled);
            Assert.StartsWith($"{AiMaintenanceIds.ConfigEditorScope}:", btn.CustomId);
        });

        // 2. 切换开关与修改参数不污染原始对象
        Assert.False(session.ToggleEnabled());
        session.SetParameters("https://api2.example.com", "deepseek-chat", "Max", 240, 1);
        Assert.True(original.Enabled);
        Assert.Equal("deepseek-reasoner", original.DefaultModel);

        // 3. 恢复默认只重置 6 个可编辑项，严格保留 ApiKeyFile 与 ApiKeyEnvironmentVariable
        session.ResetEditableToDefaults();
        var reset = session.Snapshot;
        Assert.True(reset.Enabled);
        Assert.Equal("https://api.deepseek.com", reset.BaseUrl);
        Assert.Equal("deepseek-flash", reset.DefaultModel);
        Assert.Equal("Low", reset.ReasoningEffort);
        Assert.Equal(90, reset.RequestTimeoutSeconds);
        Assert.Equal(2, reset.MaxRetries);
        Assert.Equal(secretPath, reset.ApiKeyFile);
        Assert.Equal("CUSTOM_AI_KEY", reset.ApiKeyEnvironmentVariable);

        // 4. 并发互斥与终态渲染
        Assert.True(session.TryBeginApply());
        Assert.False(session.TryBeginApply());
        Assert.False(session.TryCancel());
        session.EndApply(succeeded: true);
        Assert.True(session.IsFinished);
        Assert.True(session.IsCompleted);
        Assert.All(CollectButtons(session.Render()), btn => Assert.True(btn.IsDisabled));
        Assert.Contains("已应用", CollectAllTextDisplays(session.Render()));

        // 5. 只读预览模式：零按钮且同样不泄露路径
        var preview = AiConfigEditorSession.RenderReadOnlyPreview(original, AiKeySource.Runtime);
        Assert.Empty(CollectButtons(preview));
        var previewText = CollectAllTextDisplays(preview);
        Assert.Contains("只读", previewText);
        Assert.Contains("AllowModifyByInteraction = false", previewText);
        Assert.DoesNotContain(secretPath, previewText);
    }

    [Fact]
    public void AiMaintenanceModule_ParametersModal_BuildsSelectMenuAndValidatesAtomically()
    {
        var config = new AiConfig
        {
            BaseUrl = "https://api.deepseek.com",
            DefaultModel = "deepseek-flash",
            ReasoningEffort = "High",
            RequestTimeoutSeconds = 120,
            MaxRetries = 3,
        };

        var customId = new CustomId(AiMaintenanceIds.ConfigEditorScope, AiConfigEditorSession.ActionEditParams, $"{DeployerUserId}|abc1234567");
        var modal = AiMaintenanceModule.BuildParametersModal(customId, config);
        Assert.Equal("编辑 LLM 运行参数", modal.Title);
        Assert.Equal(5, modal.Component.Components.Count);

        var session = new AiConfigEditorContext(config, AiKeySource.SecretFile, AllowModify: true)
            .CreateSession($"{DeployerUserId}|abc1234567", DateTimeOffset.UtcNow.AddHours(1));

        // 1. 非法 BaseUrl 拒绝且不半改其他字段
        Assert.False(AiMaintenanceModule.TryApplyParametersModal(
            MakeModalData(
                (AiMaintenanceModule.FieldBaseUrl, "ftp://bad.example.com", null),
                (AiMaintenanceModule.FieldDefaultModel, "deepseek-chat", null),
                (AiMaintenanceModule.FieldReasoningEffort, null, ["Max"]),
                (AiMaintenanceModule.FieldTimeoutSeconds, "300", null),
                (AiMaintenanceModule.FieldMaxRetries, "1", null)),
            session,
            out var urlErr));
        Assert.Contains("http/https", urlErr);
        Assert.Equal("deepseek-flash", session.Snapshot.DefaultModel);

        // 2. 越界超时拒绝
        Assert.False(AiMaintenanceModule.TryApplyParametersModal(
            MakeModalData(
                (AiMaintenanceModule.FieldBaseUrl, "https://api.deepseek.com", null),
                (AiMaintenanceModule.FieldDefaultModel, "deepseek-chat", null),
                (AiMaintenanceModule.FieldReasoningEffort, null, ["Low"]),
                (AiMaintenanceModule.FieldTimeoutSeconds, "9999", null),
                (AiMaintenanceModule.FieldMaxRetries, "2", null)),
            session,
            out var timeoutErr));
        Assert.Contains("超时", timeoutErr);

        // 3. 越界重试次数拒绝
        Assert.False(AiMaintenanceModule.TryApplyParametersModal(
            MakeModalData(
                (AiMaintenanceModule.FieldBaseUrl, "https://api.deepseek.com", null),
                (AiMaintenanceModule.FieldDefaultModel, "deepseek-chat", null),
                (AiMaintenanceModule.FieldReasoningEffort, null, ["Low"]),
                (AiMaintenanceModule.FieldTimeoutSeconds, "120", null),
                (AiMaintenanceModule.FieldMaxRetries, "99", null)),
            session,
            out var retryErr));
        Assert.Contains("重试次数", retryErr);

        // 4. 合法提交（SelectMenu 通过 Values 传值并规范大小写）
        Assert.True(AiMaintenanceModule.TryApplyParametersModal(
            MakeModalData(
                (AiMaintenanceModule.FieldBaseUrl, " https://proxy.internal:8443 ", null),
                (AiMaintenanceModule.FieldDefaultModel, " deepseek-reasoner ", null),
                (AiMaintenanceModule.FieldReasoningEffort, null, ["max"]),
                (AiMaintenanceModule.FieldTimeoutSeconds, " 360 ", null),
                (AiMaintenanceModule.FieldMaxRetries, " 0 ", null)),
            session,
            out var okErr));
        Assert.Equal(string.Empty, okErr);

        var updated = session.Snapshot;
        Assert.Equal("https://proxy.internal:8443", updated.BaseUrl);
        Assert.Equal("deepseek-reasoner", updated.DefaultModel);
        Assert.Equal("Max", updated.ReasoningEffort);
        Assert.Equal(360, updated.RequestTimeoutSeconds);
        Assert.Equal(0, updated.MaxRetries);
    }

    [Fact]
    public async Task ApplySessionToConfig_PersistsOnlyEditableFieldsAndHotReloadsLiveAiClient()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var keyPath = Path.Combine(dir, "deepseek.key");
            File.WriteAllText(keyPath, "sk-hot-reload-file-key");

            var loader = CreateConfigLoader(dir, logger, keyPath, allowModify: true);
            var store = new ConfigLoaderAiConfigStore<TestBotConfig>(loader);
            var handler = new RecordingHttpHandler();

            var services = new ServiceCollection();
            services.AddSingleton(logger);
            services.AddSingleton(loader);
            services.AddLunariumAi(proxyUrl: null, sp => sp.GetRequiredService<ConfigLoader<TestBotConfig>>().Value.AiConfig);
            services.AddHttpClient(AI.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler);

            await using var provider = services.BuildServiceProvider();
            var aiClient = provider.GetRequiredService<IAiClient>();

            // 先用旧配置发一次请求
            await aiClient.CompleteAsync(new AiCompletionRequest { Instructions = "sys", Input = "hi" });
            Assert.Equal("https://api.deepseek.com/responses", handler.LastRequestUri?.ToString());
            Assert.Contains("\"deepseek-flash\"", handler.LastRequestBody);

            // 通过编辑器会话更新运行参数并应用写回
            var session = new AiConfigEditorContext(store.CurrentAiConfig, AiKeySource.SecretFile, AllowModify: true)
                .CreateSession($"{DeployerUserId}|hot001", DateTimeOffset.UtcNow.AddHours(1));
            session.SetParameters("https://proxy.lunarium.test", "deepseek-chat", "None", 200, 1);

            var errors = AiMaintenanceModule.ApplySessionToConfig(store, session);
            Assert.Empty(errors);

            // 验证磁盘写回仅改了可编辑项，ApiKeyFile / EnvVar / GuildConfigs 等完好无损
            var reloaded = new ConfigLoader<TestBotConfig>(logger, loader.FilePath);
            Assert.Equal("https://proxy.lunarium.test", reloaded.Value.AiConfig.BaseUrl);
            Assert.Equal("deepseek-chat", reloaded.Value.AiConfig.DefaultModel);
            Assert.Equal(keyPath, reloaded.Value.AiConfig.ApiKeyFile);
            Assert.Equal("LUNARIUM_TEST_AI_KEY_UNUSED", reloaded.Value.AiConfig.ApiKeyEnvironmentVariable);
            Assert.True(reloaded.Value.GuildConfigs.ContainsKey(10001UL));

            // 下一次 AI 调用无需重启即热切换到新地址与新模型
            await aiClient.CompleteAsync(new AiCompletionRequest { Instructions = "sys", Input = "hi again" });
            Assert.Equal("https://proxy.lunarium.test/responses", handler.LastRequestUri?.ToString());
            Assert.Contains("\"deepseek-chat\"", handler.LastRequestBody);
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ReloadAndOverwriteKey_EnforceGatesClearRuntimeOverrideAndNeverLeakSecret()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var keyPath = Path.Combine(dir, "secrets", "DEEPSEEK_API_KEY");
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            File.WriteAllText(keyPath, "sk-file-v1");

            var loader = CreateConfigLoader(dir, logger, keyPath, allowModify: false);
            var store = new ConfigLoaderAiConfigStore<TestBotConfig>(loader);

            var services = new ServiceCollection();
            services.AddSingleton(logger);
            services.AddSingleton(loader);
            services.AddLunariumAi(proxyUrl: null, sp => sp.GetRequiredService<ConfigLoader<TestBotConfig>>().Value.AiConfig);

            await using var provider = services.BuildServiceProvider();
            var configurator = provider.GetRequiredService<IAiKeyConfigurator>();
            var keyProvider = provider.GetRequiredService<IAiKeyProvider>();

            // 1. 运行期设置临时 Key 覆盖文件
            configurator.SetApiKey("sk-runtime-temp");
            Assert.Equal(AiKeySource.Runtime, keyProvider.GetActiveKeySource());
            Assert.Equal("sk-runtime-temp", keyProvider.GetApiKey());

            // 2. 磁盘替换新 Key 后执行「重载密钥」：验证可读并自动清除运行期覆盖，使文件新 Key 立即生效
            const string fileKeyV2 = "sk-file-reloaded-v2-secret";
            File.WriteAllText(keyPath, $"  {fileKeyV2}\n");

            var reloadOk = AiMaintenanceModule.ExecuteReloadKey(store, configurator, keyProvider, logger);
            Assert.True(reloadOk.Success);
            Assert.True(reloadOk.ClearedRuntimeKey);
            Assert.Equal(fileKeyV2.Length, reloadOk.KeyLength);
            Assert.Equal(AiKeySource.SecretFile, reloadOk.ActiveSource);
            Assert.Equal(fileKeyV2, keyProvider.GetApiKey());
            Assert.DoesNotContain(fileKeyV2, reloadOk.Message);

            // 3. 文件丢失时重载失败，且不破坏已有的运行期内存 Key
            configurator.SetApiKey("sk-runtime-backup");
            File.Delete(keyPath);

            var reloadMissing = AiMaintenanceModule.ExecuteReloadKey(store, configurator, keyProvider, logger);
            Assert.False(reloadMissing.Success);
            Assert.Contains("不存在", reloadMissing.Message);
            Assert.Equal(AiKeySource.Runtime, keyProvider.GetActiveKeySource());
            Assert.Equal("sk-runtime-backup", keyProvider.GetApiKey());

            // 4. AllowModifyByInteraction == false 时拒绝「覆盖密钥」
            var overwriteBlocked = AiMaintenanceModule.ExecuteOverwriteKey(store, configurator, keyProvider, "sk-should-not-write", logger);
            Assert.False(overwriteBlocked.Success);
            Assert.Contains("AllowModifyByInteraction = false", overwriteBlocked.Message);
            Assert.False(File.Exists(keyPath));

            // 5. 开启交互修改后执行「覆盖密钥」：0600 原子写入 + 清除运行期覆盖 + 新密钥立即生效 + 不回显明文
            Assert.Empty(loader.TryUpdate(root => root.DeployerConfig.AllowModifyByInteraction = true));
            const string overwrittenSecret = "sk-overwritten-secret-2026";

            var overwriteOk = AiMaintenanceModule.ExecuteOverwriteKey(store, configurator, keyProvider, $" {overwrittenSecret} ", logger);
            Assert.True(overwriteOk.Success);
            Assert.True(overwriteOk.ClearedRuntimeKey);
            Assert.Equal(overwrittenSecret.Length, overwriteOk.KeyLength);
            Assert.Equal(AiKeySource.SecretFile, overwriteOk.ActiveSource);
            Assert.Equal(overwrittenSecret, keyProvider.GetApiKey());
            Assert.DoesNotContain(overwrittenSecret, overwriteOk.Message);
            Assert.Equal(overwrittenSecret, File.ReadAllText(keyPath));

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
            }
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task MaintainerAuthStatusCardAndInteractionServiceRegistration_AllWorkCleanly()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var loader = CreateConfigLoader(dir, logger, apiKeyFile: null, allowModify: true);
            var store = new ConfigLoaderAiConfigStore<TestBotConfig>(loader);

            // 1. 维护者鉴权（部署者/主维护者放行，陌生人/空用户拒绝）
            Assert.Null(await AiMaintenanceModule.ValidateMaintainerAsync(new StubInteractionContext(CreateFakeUser(DeployerUserId)), store));
            Assert.Null(await AiMaintenanceModule.ValidateMaintainerAsync(new StubInteractionContext(CreateFakeUser(PrimaryMaintainerUserId)), store));
            Assert.NotNull(await AiMaintenanceModule.ValidateMaintainerAsync(new StubInteractionContext(CreateFakeUser(StrangerUserId)), store));
            Assert.NotNull(await AiMaintenanceModule.ValidateMaintainerAsync(new StubInteractionContext(null), store));

            // 2. 状态卡片与文案检查
            var statusCard = AiMaintenanceModule.BuildStatusCard(
                loader.Value.AiConfig,
                AiKeySource.EnvironmentVariable,
                hasReadableFileKey: false,
                hasEnvKey: true);
            var statusText = CollectAllTextDisplays(statusCard);
            Assert.Contains("LLM 运行状态", statusText);
            Assert.Contains("环境变量", statusText);
            Assert.Contains("正常启用", statusText);

            // 3. 真实 InteractionService 模块注册：校验顶层组名与全部 6 个斜杠命令 + 全部组件/模态路由
            var services = new ServiceCollection()
                .AddSingleton(logger)
                .AddSingleton(loader)
                .AddDiscordSocketClient()
                .AddInteractionService()
                .AddStatusNotifier()
                .AddSessionManager()
                .AddLunariumAi(proxyUrl: null, sp => sp.GetRequiredService<ConfigLoader<TestBotConfig>>().Value.AiConfig)
                .AddLunariumAiInteraction<TestBotConfig>()
                .BuildServiceProvider();

            await using (services)
            {
                var interactions = services.GetRequiredService<InteractionService>();
                var module = await interactions.AddLunariumAiInteractionModulesAsync(services);

                Assert.Equal(AiMaintenanceIds.SlashGroupName, module.SlashGroupName);
                Assert.Equal(6, module.SlashCommands.Count);
                Assert.Contains(module.SlashCommands, c => c.Name == "编辑");
                Assert.Contains(module.SlashCommands, c => c.Name == "状态");
                Assert.Contains(module.SlashCommands, c => c.Name == "设置密钥");
                Assert.Contains(module.SlashCommands, c => c.Name == "清除密钥");
                Assert.Contains(module.SlashCommands, c => c.Name == "重载密钥");
                Assert.Contains(module.SlashCommands, c => c.Name == "覆盖密钥");

                Assert.Contains(module.ComponentCommands, c => c.Name == AiMaintenanceIds.KeyEntryButtonCustomIdString);
                Assert.Contains(module.ComponentCommands, c => c.Name == "aicfg:*:*");
                Assert.Contains(module.ModalCommands, c => c.Name == AiMaintenanceIds.KeySetModalCustomId);
                Assert.Contains(module.ModalCommands, c => c.Name == AiMaintenanceIds.KeyOverwriteModalCustomId);
                Assert.Contains(module.ModalCommands, c => c.Name == "aicfg:*:*");
            }
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    private sealed class TestGuildConfig : IValidatableObject
    {
        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) => [];
    }

    private sealed class TestBotConfig : BotConfig<TestGuildConfig>, IAiConfigHost
    {
        public AiConfig AiConfig { get; set; } = new();

        protected override IEnumerable<ValidationResult> ValidateAdditional(ValidationContext validationContext) =>
            ConfigValidation.Check(AiConfig, nameof(AiConfig));
    }

    private static ConfigLoader<TestBotConfig> CreateConfigLoader(
        string dir,
        ILogger logger,
        string? apiKeyFile,
        bool allowModify)
    {
        var path = Path.Combine(dir, "appsettings.json");
        var cfg = new TestBotConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [DeployerUserId],
                PrimaryMaintainerId = PrimaryMaintainerUserId,
                LogChannelId = 900001UL,
                AllowModifyByInteraction = allowModify,
            },
            AiConfig = new AiConfig
            {
                Enabled = true,
                BaseUrl = "https://api.deepseek.com",
                DefaultModel = "deepseek-flash",
                ReasoningEffort = "Low",
                ApiKeyFile = apiKeyFile,
                ApiKeyEnvironmentVariable = "LUNARIUM_TEST_AI_KEY_UNUSED",
                RequestTimeoutSeconds = 90,
                MaxRetries = 0,
            },
            GuildConfigs = new Dictionary<ulong, TestGuildConfig>
            {
                [10001UL] = new(),
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        return new ConfigLoader<TestBotConfig>(logger, path);
    }

    private static IModalInteractionData MakeModalData(
        params (string CustomId, string? Value, string[]? Values)[] components)
    {
        var items = components
            .Select(entry => CreateModalComponent(entry.CustomId, entry.Value, entry.Values))
            .ToArray();

        var proxy = DispatchProxy.Create<IModalInteractionData, FakeModalDataProxy>();
        ((FakeModalDataProxy)(object)proxy).Components = items;
        return proxy;
    }

    private static IComponentInteractionData CreateModalComponent(string customId, string? value, string[]? values)
    {
        var proxy = DispatchProxy.Create<IComponentInteractionData, FakeModalComponentProxy>();
        var state = (FakeModalComponentProxy)(object)proxy;
        state.CustomId = customId;
        state.Value = value;
        state.Values = values;
        return proxy;
    }

    private static IUser CreateFakeUser(ulong id)
    {
        var proxy = DispatchProxy.Create<IUser, FakeUserProxy>();
        ((FakeUserProxy)(object)proxy).UserId = id;
        return proxy;
    }

    private static int CountAllComponents(MessageComponent root)
    {
        var count = 0;
        Walk(root.Components, _ => count++);
        return count;
    }

    private static List<ButtonComponent> CollectButtons(MessageComponent root)
    {
        var buttons = new List<ButtonComponent>();
        Walk(root.Components, item =>
        {
            if (item is ButtonComponent button)
            {
                buttons.Add(button);
            }
        });
        return buttons;
    }

    private static string CollectAllTextDisplays(MessageComponent root)
    {
        var texts = new List<string>();
        Walk(root.Components, item =>
        {
            if (item is TextDisplayComponent td)
            {
                texts.Add(td.Content);
            }
        });
        return string.Join("\n", texts);
    }

    private static void Walk(IEnumerable<IMessageComponent> components, Action<IMessageComponent> visitor)
    {
        foreach (var item in components)
        {
            visitor(item);
            switch (item)
            {
                case ContainerComponent container:
                    Walk(container.Components, visitor);
                    break;
                case ActionRowComponent row:
                    Walk(row.Components, visitor);
                    break;
                case SectionComponent section:
                    Walk(section.Components, visitor);
                    if (section.Accessory is not null)
                    {
                        visitor(section.Accessory);
                    }
                    break;
            }
        }
    }

    private static ILogger CreateLogger() =>
        new LoggerBuilder().SetLoggerName($"AiInteractionTest-{Guid.NewGuid():N}").Build();

    private static async Task DisposeLoggerAsync(ILogger logger)
    {
        if (logger is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-ai-interaction-{Guid.NewGuid():N}");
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

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_Id"
                ? UserId
                : targetMethod?.ReturnType.IsValueType == true
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null;
    }

    private class FakeModalDataProxy : DispatchProxy
    {
        public IReadOnlyCollection<IComponentInteractionData> Components { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_Components"
                ? Components
                : targetMethod?.ReturnType.IsValueType == true
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null;
    }

    private class FakeModalComponentProxy : DispatchProxy
    {
        public string CustomId { get; set; } = string.Empty;
        public string? Value { get; set; }
        public string[]? Values { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name switch
            {
                "get_CustomId" => CustomId,
                "get_Value" => Value,
                "get_Values" => (IReadOnlyCollection<string>?)Values,
                _ => targetMethod?.ReturnType.IsValueType == true
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null,
            };
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            LastRequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            const string body = """
            {
              "id": "resp_ai_interaction_test",
              "status": "completed",
              "model": "deepseek-chat",
              "output": [
                {
                  "type": "message",
                  "role": "assistant",
                  "content": [
                    {
                      "type": "output_text",
                      "text": "ok"
                    }
                  ]
                }
              ],
              "usage": {
                "input_tokens": 10,
                "output_tokens": 2
              }
            }
            """;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
