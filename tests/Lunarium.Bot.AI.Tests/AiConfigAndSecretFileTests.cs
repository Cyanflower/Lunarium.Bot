using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.AI.Tests;

public sealed class AiConfigAndSecretFileTests
{
    [Fact]
    public void AiConfig_Validate_ChecksBoundsAndAllowsNonExistentApiKeyFile()
    {
        var valid = new AiConfig
        {
            Enabled = true,
            BaseUrl = "https://api.deepseek.com",
            DefaultModel = "deepseek-flash",
            ReasoningEffort = "High",
            ApiKeyFile = "/nonexistent/path/DEEPSEEK_API_KEY",
            RequestTimeoutSeconds = 300,
            MaxRetries = 2,
        };

        var validResults = valid.Validate(new ValidationContext(valid)).ToList();
        Assert.Empty(validResults);
        Assert.Equal(AiReasoningEffort.High, valid.ParseReasoningEffort());

        var invalid = new AiConfig
        {
            BaseUrl = "ftp://bad-scheme",
            DefaultModel = "   ",
            ReasoningEffort = "Ultra",
            RequestTimeoutSeconds = 0,
            MaxRetries = -1,
        };

        var errors = invalid.Validate(new ValidationContext(invalid)).ToList();
        Assert.Contains(errors, r => r.MemberNames.Contains(nameof(AiConfig.BaseUrl)));
        Assert.Contains(errors, r => r.MemberNames.Contains(nameof(AiConfig.DefaultModel)));
        Assert.Contains(errors, r => r.MemberNames.Contains(nameof(AiConfig.ReasoningEffort)));
        Assert.Contains(errors, r => r.MemberNames.Contains(nameof(AiConfig.RequestTimeoutSeconds)));
        Assert.Contains(errors, r => r.MemberNames.Contains(nameof(AiConfig.MaxRetries)));
    }

    [Fact]
    public async Task KeyProvider_SupportsSecretFilePrecedence_HotSwap_OversizedGuard_AndKeySource()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-ai-secret-{Guid.NewGuid():N}");
        var envName = $"LUNARIUM_AI_TEST_SECRET_{Guid.NewGuid():N}";
        Directory.CreateDirectory(dir);

        try
        {
            var keyFile = Path.Combine(dir, "DEEPSEEK_API_KEY");
            File.WriteAllText(keyFile, "  file-key-v1\r\n");
            Environment.SetEnvironmentVariable(envName, "env-key-fallback");

            var liveConfig = new AiConfig
            {
                ApiKeyFile = keyFile,
                ApiKeyEnvironmentVariable = envName,
            };

            var services = new ServiceCollection();
            services.AddSingleton<Lunarium.Logging.ILogger>(_ =>
                new Lunarium.Logging.LoggerBuilder().SetLoggerName($"AiSecretTest-{Guid.NewGuid():N}").Build());
            services.AddLunariumAi(proxyUrl: null, _ => liveConfig);

            await using var provider = services.BuildServiceProvider();
            var keyProvider = provider.GetRequiredService<IAiKeyProvider>();
            var keyConfig = provider.GetRequiredService<IAiKeyConfigurator>();

            // 1. 密钥文件优先于环境变量，并自动 Trim
            Assert.Equal("file-key-v1", keyProvider.GetApiKey());
            Assert.Equal(AiKeySource.SecretFile, keyProvider.GetActiveKeySource());

            // 2. 磁盘密钥文件被替换后立即热生效
            File.WriteAllText(keyFile, "file-key-v2\n");
            Assert.Equal("file-key-v2", keyProvider.GetApiKey());
            Assert.Equal(AiKeySource.SecretFile, keyProvider.GetActiveKeySource());

            // 3. 运行期 SetApiKey 优先级高于密钥文件
            keyConfig.SetApiKey("runtime-override-key");
            Assert.Equal("runtime-override-key", keyProvider.GetApiKey());
            Assert.Equal(AiKeySource.Runtime, keyProvider.GetActiveKeySource());

            // 4. 清除运行期 Key 后回落到密钥文件
            keyConfig.SetApiKey(null);
            Assert.Equal("file-key-v2", keyProvider.GetApiKey());
            Assert.Equal(AiKeySource.SecretFile, keyProvider.GetActiveKeySource());

            // 5. 密钥文件超 4 KB 上限时拒绝并回落到环境变量
            File.WriteAllText(keyFile, new string('x', 5000));
            Assert.Equal("env-key-fallback", keyProvider.GetApiKey());
            Assert.Equal(AiKeySource.EnvironmentVariable, keyProvider.GetActiveKeySource());

            // 6. 环境变量清空后无可用密钥
            Environment.SetEnvironmentVariable(envName, null);
            Assert.Null(keyProvider.GetApiKey());
            Assert.Equal(AiKeySource.None, keyProvider.GetActiveKeySource());
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AddLunariumAi_WithDynamicAiConfig_HotUpdatesBaseUrlAndDefaultModel()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-ai-hot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        try
        {
            var keyFile = Path.Combine(dir, "key");
            File.WriteAllText(keyFile, "sk-hot-1");

            var liveConfig = new AiConfig
            {
                BaseUrl = "https://first.example.test",
                DefaultModel = "model-a",
                ApiKeyFile = keyFile,
                ApiKeyEnvironmentVariable = $"UNUSED_{Guid.NewGuid():N}",
                MaxRetries = 0,
            };

            var handler = new CapturingHandler();
            var services = new ServiceCollection();
            services.AddSingleton<Lunarium.Logging.ILogger>(_ =>
                new Lunarium.Logging.LoggerBuilder().SetLoggerName($"AiHotTest-{Guid.NewGuid():N}").Build());
            services.AddLunariumAi(proxyUrl: null, _ => liveConfig);
            services.AddHttpClient(ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler);

            await using var provider = services.BuildServiceProvider();
            var client = provider.GetRequiredService<IAiClient>();

            await client.CompleteAsync(new AiCompletionRequest { Instructions = "sys", Input = "hi" });
            Assert.Equal("https://first.example.test/responses", handler.LastRequestUri);
            Assert.Equal("model-a", handler.LastRequestedModel);
            Assert.Equal("Bearer sk-hot-1", handler.LastAuthHeader);

            // 热替换为新 AiConfig 与新密钥文件内容，无需重建容器
            File.WriteAllText(keyFile, "sk-hot-2");
            liveConfig = new AiConfig
            {
                BaseUrl = "https://second.example.test/v1",
                DefaultModel = "model-b",
                ApiKeyFile = keyFile,
                ApiKeyEnvironmentVariable = liveConfig.ApiKeyEnvironmentVariable,
                MaxRetries = 0,
            };

            await client.CompleteAsync(new AiCompletionRequest { Instructions = "sys", Input = "hi again" });
            Assert.Equal("https://second.example.test/v1/responses", handler.LastRequestUri);
            Assert.Equal("model-b", handler.LastRequestedModel);
            Assert.Equal("Bearer sk-hot-2", handler.LastAuthHeader);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? LastRequestUri { get; private set; }
        public string? LastAuthHeader { get; private set; }
        public string? LastRequestedModel { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri?.ToString();
            LastAuthHeader = request.Headers.Authorization?.ToString();
            var rawBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(rawBody);
            LastRequestedModel = doc.RootElement.GetProperty("model").GetString();

            var responseJson = """
            {
              "id": "resp_hot_test",
              "status": "completed",
              "model": "ok-model",
              "output": [
                {
                  "type": "message",
                  "role": "assistant",
                  "content": [
                    { "type": "output_text", "text": "pong" }
                  ]
                }
              ],
              "usage": { "input_tokens": 5, "output_tokens": 2 }
            }
            """;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            };
        }
    }
}
