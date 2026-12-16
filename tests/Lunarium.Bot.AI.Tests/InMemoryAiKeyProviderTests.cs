using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.AI.Tests;

public sealed class InMemoryAiKeyProviderTests
{
    [Fact]
    public async Task KeyResolution_FollowsConfiguredThenRuntimeThenEnvironmentPrecedence()
    {
        var envName = $"LUNARIUM_AI_TEST_KEY_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(envName, "  env-key-123  ");

        try
        {
            await using var provider = BuildProvider(apiKey: "  cfg-key-456  ", envName: envName);
            var keyProvider = provider.GetRequiredService<IAiKeyProvider>();
            var keyConfig = provider.GetRequiredService<IAiKeyConfigurator>();

            // 1. 显式配置的 AiOptions.ApiKey 优先级最高，且自动 Trim
            keyConfig.SetApiKey("  runtime-key-789  ");
            Assert.True(keyConfig.HasRuntimeKey);
            Assert.Equal("cfg-key-456", keyProvider.GetApiKey());

            // 2. 没有显式配置时，运行期 Key 优先于环境变量
            await using var providerNoCfg = BuildProvider(apiKey: "   ", envName: envName);
            var kp2 = providerNoCfg.GetRequiredService<IAiKeyProvider>();
            var kc2 = providerNoCfg.GetRequiredService<IAiKeyConfigurator>();

            Assert.Equal("env-key-123", kp2.GetApiKey());

            kc2.SetApiKey("  runtime-key-789  ");
            Assert.True(kc2.HasRuntimeKey);
            Assert.Equal("runtime-key-789", kp2.GetApiKey());

            // 3. 传入空白或 null 清除运行期 Key 后，回落到环境变量
            kc2.SetApiKey("   ");
            Assert.False(kc2.HasRuntimeKey);
            Assert.Equal("env-key-123", kp2.GetApiKey());
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    public async Task KeyResolution_ReturnsNull_WhenNoSourceIsConfigured()
    {
        await using var provider = BuildProvider(apiKey: null, envName: "");
        var keyProvider = provider.GetRequiredService<IAiKeyProvider>();
        var client = provider.GetRequiredService<IAiClient>();

        Assert.Null(keyProvider.GetApiKey());
        Assert.False(client.IsAvailable);
    }

    private static ServiceProvider BuildProvider(string? apiKey, string envName)
    {
        var services = new ServiceCollection();
        services.AddSingleton<Lunarium.Logging.ILogger>(_ =>
            new Lunarium.Logging.LoggerBuilder().SetLoggerName($"KeyTest-{Guid.NewGuid():N}").Build());
        services.AddLunariumAi(o =>
        {
            o.ApiKey = apiKey;
            o.ApiKeyEnvironmentVariable = envName;
        });
        return services.BuildServiceProvider();
    }
}
