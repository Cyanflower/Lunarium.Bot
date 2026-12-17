using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;

namespace Lunarium.Bot.Framework.Tests.Configuration;

public sealed class BotConfigModelsTests
{
    private sealed class SampleGuildConfig : IValidatableObject
    {
        [SnowflakeId]
        public ulong ChannelId { get; set; }

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) => [];
    }

    private sealed class SampleBotConfig : BotConfig<SampleGuildConfig>;

    [Fact]
    public void BotConfig_AllowsZeroPrimaryMaintainerAndLogChannel_AndValidatesAllSharedSections()
    {
        var valid = new SampleBotConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [1001UL],
                PrimaryMaintainerId = 0,
                LogChannelId = 0,
            },
            HealthConfig = new HealthConfig
            {
                Enabled = false,
                Host = "invalid host !!", // Enabled = false 时跳过校验
                Port = 1,
            },
            RpcConfig = new RpcConfig
            {
                Local = new LocalRpcServerConfig { Enabled = false, Host = "example.com", Port = 1 },
                Remote = new Dictionary<string, RemoteRpcTargetConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Archive"] = new() { Scheme = "http", Host = "127.0.0.1", Port = 52002, TimeoutSeconds = 30 },
                    ["Ipv6Local"] = new() { Scheme = "https", Host = "::1", Port = 52003, TimeoutSeconds = 15 },
                },
            },
            GuildConfigs = new Dictionary<ulong, SampleGuildConfig>
            {
                [12345UL] = new() { ChannelId = 67890UL },
            },
        };

        Assert.Empty(ConfigLoader<SampleBotConfig>.Validate(valid));
        Assert.Equal([1001UL], valid.DeployerConfig.GetMaintainerIds().OrderBy(x => x).ToArray());
        Assert.True(valid.RpcConfig.TryGetRemote("archive", out var archive));
        Assert.Equal(new Uri("http://127.0.0.1:52002/"), archive.BuildBaseAddress());
        Assert.True(valid.RpcConfig.TryGetRemote("ipv6local", out var ipv6));
        Assert.Equal(new Uri("https://[::1]:52003/"), ipv6.BuildBaseAddress());
    }

    [Fact]
    public void BotConfig_RejectsInvalidHealth_NonLoopbackRpc_AndZeroGuildKey()
    {
        var invalid = new SampleBotConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [0UL],
                PrimaryMaintainerId = 2002UL,
            },
            HealthConfig = new HealthConfig
            {
                Enabled = true,
                Host = "bad host name",
                Port = 80,
            },
            RpcConfig = new RpcConfig
            {
                Local = new LocalRpcServerConfig { Enabled = true, Host = "10.0.0.5", Port = 99999 },
                Remote = new Dictionary<string, RemoteRpcTargetConfig>
                {
                    ["Archive"] = new() { Scheme = "ftp", Host = "example.com", Port = 80, TimeoutSeconds = 0 },
                },
            },
            GuildConfigs = new Dictionary<ulong, SampleGuildConfig>
            {
                [0UL] = new() { ChannelId = 0UL },
            },
        };

        var errors = ConfigLoader<SampleBotConfig>.Validate(invalid);
        Assert.Contains(errors, e => e.Contains("DeployerConfig.DeployerIds"));
        Assert.Contains(errors, e => e.Contains("HealthConfig.Host"));
        Assert.Contains(errors, e => e.Contains("HealthConfig.Port"));
        Assert.Contains(errors, e => e.Contains("RpcConfig.Local.Host"));
        Assert.Contains(errors, e => e.Contains("RpcConfig.Local.Port"));
        Assert.Contains(errors, e => e.Contains("RpcConfig.Remote[Archive].Scheme"));
        Assert.Contains(errors, e => e.Contains("RpcConfig.Remote[Archive].Host"));
        Assert.Contains(errors, e => e.Contains("RpcConfig.Remote[Archive].Port"));
        Assert.Contains(errors, e => e.Contains("RpcConfig.Remote[Archive].TimeoutSeconds"));
        Assert.Contains(errors, e => e.Contains("GuildConfigs"));
    }

    [Fact]
    public void HealthConfig_AllowsNonLoopbackMonitorHost_WhenEnabled()
    {
        var cfg = new SampleBotConfig
        {
            HealthConfig = new HealthConfig
            {
                Enabled = true,
                Host = "10.0.1.20",
                Port = 52000,
            },
        };

        Assert.Empty(ConfigLoader<SampleBotConfig>.Validate(cfg));
    }

    [Fact]
    public void SecretFileReader_ReadsTrimmedFile_FallsBackToEnv_AndRejectsOversizedFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-secret-test-{Guid.NewGuid():N}");
        var envVar = $"LUNARIUM_TEST_SECRET_{Guid.NewGuid():N}";
        Directory.CreateDirectory(dir);

        try
        {
            Environment.SetEnvironmentVariable(envVar, "  env-fallback-token  ");

            // 1. 密钥文件优先，且自动 Trim 尾随换行
            var secretPath = Path.Combine(dir, "token.secret");
            File.WriteAllText(secretPath, "  file-secret-token\r\n");
            Assert.Equal("file-secret-token", SecretFileReader.ReadSecret(secretPath, envVar));

            // 2. 文件不存在时回落环境变量
            var missingPath = Path.Combine(dir, "does-not-exist.secret");
            Assert.Null(SecretFileReader.ReadFile(missingPath));
            Assert.Equal("env-fallback-token", SecretFileReader.ReadSecret(missingPath, envVar));

            // 3. 文件为空白时回落环境变量
            var blankPath = Path.Combine(dir, "blank.secret");
            File.WriteAllText(blankPath, "   \n\t  ");
            Assert.Null(SecretFileReader.ReadFile(blankPath));
            Assert.Equal("env-fallback-token", SecretFileReader.ReadSecret(blankPath, envVar));

            // 4. 文件超 4 KB 上限时拒绝并回落环境变量
            var oversizedPath = Path.Combine(dir, "huge.secret");
            File.WriteAllText(oversizedPath, new string('a', SecretFileReader.MaxSecretBytes + 16));
            Assert.Null(SecretFileReader.ReadFile(oversizedPath));
            Assert.Equal("env-fallback-token", SecretFileReader.ReadSecret(oversizedPath, envVar));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
