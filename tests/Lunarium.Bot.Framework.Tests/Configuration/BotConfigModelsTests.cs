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
    public void HealthFallbackConfig_ValidatesEvenWhenHealthMonitorDisabled_AndSkipsWhenFallbackDisabled()
    {
        var defaultValid = new SampleBotConfig
        {
            HealthConfig = new HealthConfig { Enabled = false },
        };
        Assert.Empty(ConfigLoader<SampleBotConfig>.Validate(defaultValid));

        var invalidFallback = new SampleBotConfig
        {
            HealthConfig = new HealthConfig
            {
                Enabled = false,
                Fallback = new HealthFallbackConfig
                {
                    Enabled = true,
                    MinSeverity = (Lunarium.Bot.Proto.Health.IncidentSeverity)99,
                    DedupeMinutes = 0,
                    MaxAlertsPerMinute = 100,
                    MonitorUnreachableAlertSeconds = 10,
                },
            },
        };
        var errors = ConfigLoader<SampleBotConfig>.Validate(invalidFallback);
        Assert.Contains(errors, e => e.Contains("HealthConfig.Fallback.MinSeverity"));
        Assert.Contains(errors, e => e.Contains("HealthConfig.Fallback.DedupeMinutes"));
        Assert.Contains(errors, e => e.Contains("HealthConfig.Fallback.MaxAlertsPerMinute"));
        Assert.Contains(errors, e => e.Contains("HealthConfig.Fallback.MonitorUnreachableAlertSeconds"));

        var zeroSentinelValid = new SampleBotConfig
        {
            HealthConfig = new HealthConfig
            {
                Enabled = false,
                Fallback = new HealthFallbackConfig
                {
                    Enabled = true,
                    MonitorUnreachableAlertSeconds = 0,
                },
            },
        };
        Assert.Empty(ConfigLoader<SampleBotConfig>.Validate(zeroSentinelValid));

        var disabledFallback = new SampleBotConfig
        {
            HealthConfig = new HealthConfig
            {
                Enabled = false,
                Fallback = new HealthFallbackConfig
                {
                    Enabled = false,
                    DedupeMinutes = 0,
                    MaxAlertsPerMinute = 0,
                    MonitorUnreachableAlertSeconds = 5,
                },
            },
        };
        Assert.Empty(ConfigLoader<SampleBotConfig>.Validate(disabledFallback));
    }

    [Fact]
    public void HealthConfig_EnforcesLoopbackHost_AndValidatesOptionalFields()
    {
        var nonLoopbackIp = new SampleBotConfig
        {
            HealthConfig = new HealthConfig
            {
                Enabled = true,
                Host = "10.0.1.20",
                Port = 52000,
            },
        };
        Assert.Contains(
            ConfigLoader<SampleBotConfig>.Validate(nonLoopbackIp),
            e => e.Contains("HealthConfig.Host") && e.Contains("环回地址"));

        var nonLoopbackDomain = new SampleBotConfig
        {
            HealthConfig = new HealthConfig
            {
                Enabled = true,
                Host = "monitor.example.com",
                Port = 52000,
            },
        };
        Assert.Contains(
            ConfigLoader<SampleBotConfig>.Validate(nonLoopbackDomain),
            e => e.Contains("HealthConfig.Host"));

        var invalidUnit = new SampleBotConfig
        {
            HealthConfig = new HealthConfig
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = 52000,
                SystemdUnit = "bad unit; rm -rf /",
            },
        };
        Assert.Contains(
            ConfigLoader<SampleBotConfig>.Validate(invalidUnit),
            e => e.Contains("HealthConfig.SystemdUnit"));

        string[] loopbackHosts = ["127.0.0.1", "localhost", "::1", "[::1]"];
        foreach (var host in loopbackHosts)
        {
            var valid = new SampleBotConfig
            {
                HealthConfig = new HealthConfig
                {
                    Enabled = true,
                    Host = host,
                    Port = 52000,
                    SystemdUnit = "lunariumbot-ticket.service",
                },
            };
            Assert.Empty(ConfigLoader<SampleBotConfig>.Validate(valid));
        }

        Assert.Equal(
            new Uri("http://[::1]:52000/"),
            new HealthConfig { Host = "[::1]", Port = 52000 }.BuildBaseAddress());
        Assert.Equal(
            new Uri("http://127.0.0.1:52001/"),
            new HealthConfig { Host = "127.0.0.1", Port = 52001 }.BuildBaseAddress());

        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-health-token-{Guid.NewGuid():N}");
        var customEnvVar = $"LUNARIUM_HEALTH_TOKEN_CUSTOM_{Guid.NewGuid():N}";
        var defaultEnvVar = HealthConfig.DefaultAuthTokenEnvVar;
        var previousDefault = Environment.GetEnvironmentVariable(defaultEnvVar);
        Directory.CreateDirectory(dir);

        try
        {
            Environment.SetEnvironmentVariable(defaultEnvVar, "default-health-token");
            var cfg = new HealthConfig();
            Assert.Equal("default-health-token", cfg.ResolveAuthToken());

            Environment.SetEnvironmentVariable(customEnvVar, "custom-health-token");
            cfg.AuthTokenEnvVar = customEnvVar;
            Assert.Equal("custom-health-token", cfg.ResolveAuthToken());

            var tokenPath = Path.Combine(dir, "health.token");
            File.WriteAllText(tokenPath, "  file-health-token\n");
            cfg.AuthTokenFile = tokenPath;
            Assert.Equal("file-health-token", cfg.ResolveAuthToken());
        }
        finally
        {
            Environment.SetEnvironmentVariable(defaultEnvVar, previousDefault);
            Environment.SetEnvironmentVariable(customEnvVar, null);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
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

    [Fact]
    public void SecretFileReader_TryWriteFileAndTryReadFile_WritesAtomic0600AndValidatesInputs()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-secret-write-{Guid.NewGuid():N}");
        var nestedPath = Path.Combine(dir, "nested", "DEEPSEEK_API_KEY");

        try
        {
            // 1. 校验非法输入
            Assert.False(SecretFileReader.TryWriteFile(null, "sk-abc", out var noPathErr));
            Assert.Contains("未配置", noPathErr);

            Assert.False(SecretFileReader.TryWriteFile(nestedPath, "   ", out var emptyErr));
            Assert.Contains("不能为空", emptyErr);

            Assert.False(SecretFileReader.TryWriteFile(nestedPath, "sk-line1\nsk-line2", out var multiLineErr));
            Assert.Contains("换行符", multiLineErr);

            Assert.False(SecretFileReader.TryWriteFile(nestedPath, new string('x', SecretFileReader.MaxSecretBytes + 1), out var tooLongErr));
            Assert.Contains("超过上限", tooLongErr);

            // 2. 自动建父目录并原子写入，无 BOM 且 Trim 首尾空白
            Assert.True(SecretFileReader.TryWriteFile(nestedPath, "  sk-initial-key  ", out var writeErr));
            Assert.Equal(string.Empty, writeErr);

            var rawBytes = File.ReadAllBytes(nestedPath);
            Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
            Assert.True(SecretFileReader.TryReadFile(nestedPath, out var readBack, out var readErr));
            Assert.Equal("sk-initial-key", readBack);
            Assert.Equal(string.Empty, readErr);

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(nestedPath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            // 3. 再次覆写新值并确保无残留临时文件
            Assert.True(SecretFileReader.TryWriteFile(nestedPath, "sk-rotated-key-2026", out _));
            Assert.True(SecretFileReader.TryReadFile(nestedPath, out var rotated, out _));
            Assert.Equal("sk-rotated-key-2026", rotated);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(nestedPath)!));

            // 4. TryReadFile 缺失诊断
            Assert.False(SecretFileReader.TryReadFile(Path.Combine(dir, "missing"), out _, out var missingErr));
            Assert.Contains("不存在", missingErr);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void DeployerConfig_BotTokenFile_ValidatesAbsolutePath_AndResolvesWithEnvFallback()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-bottoken-test-{Guid.NewGuid():N}");
        var defaultEnvVar = $"LUNARIUM_DEFAULT_BOT_TOKEN_{Guid.NewGuid():N}";
        var customEnvVar = $"LUNARIUM_CUSTOM_BOT_TOKEN_{Guid.NewGuid():N}";
        Directory.CreateDirectory(dir);

        try
        {
            // 1. 相对路径应被 Validate 拒绝
            var relativeCfg = new SampleBotConfig
            {
                DeployerConfig = new DeployerConfig
                {
                    BotTokenFile = "secrets/bot.token",
                },
            };
            var relativeErrors = ConfigLoader<SampleBotConfig>.Validate(relativeCfg);
            Assert.Contains(relativeErrors, e => e.Contains("DeployerConfig.BotTokenFile") && e.Contains("绝对路径"));

            // 2. 绝对路径即使文件暂不存在也允许通过配置校验（启动时自动回落到环境变量）
            var missingPath = Path.Combine(dir, "missing.token");
            var missingCfg = new SampleBotConfig
            {
                DeployerConfig = new DeployerConfig
                {
                    BotTokenFile = missingPath,
                },
            };
            Assert.Empty(ConfigLoader<SampleBotConfig>.Validate(missingCfg));

            // 3. 文件不存在且未设置环境变量时，ResolveBotToken 返回 null，ResolveRequiredBotToken 抛明确异常
            Assert.Null(missingCfg.DeployerConfig.ResolveBotToken(defaultEnvVar));
            var missingEx = Assert.Throws<InvalidOperationException>(
                () => missingCfg.DeployerConfig.ResolveRequiredBotToken(defaultEnvVar));
            Assert.Contains(missingPath, missingEx.Message);
            Assert.Contains(defaultEnvVar, missingEx.Message);

            // 4. 文件不存在时回落到默认环境变量
            Environment.SetEnvironmentVariable(defaultEnvVar, "  env-default-token  ");
            Assert.Equal("env-default-token", missingCfg.DeployerConfig.ResolveBotToken(defaultEnvVar));
            Assert.Equal("env-default-token", missingCfg.DeployerConfig.ResolveRequiredBotToken(defaultEnvVar));

            // 5. BotTokenEnvVar 覆盖默认环境变量名
            Environment.SetEnvironmentVariable(customEnvVar, "env-custom-token");
            missingCfg.DeployerConfig.BotTokenEnvVar = customEnvVar;
            Assert.Equal("env-custom-token", missingCfg.DeployerConfig.ResolveRequiredBotToken(defaultEnvVar));

            // 6. BotTokenFile 存在且有效时优先于环境变量（并自动 Trim）
            var tokenPath = Path.Combine(dir, "bot.token");
            File.WriteAllText(tokenPath, "  file-bot-token\n");
            var fileCfg = new DeployerConfig
            {
                BotTokenFile = tokenPath,
                BotTokenEnvVar = customEnvVar,
            };
            Assert.Equal("file-bot-token", fileCfg.ResolveBotToken(defaultEnvVar));
            Assert.Equal("file-bot-token", fileCfg.ResolveRequiredBotToken(defaultEnvVar));

            // 7. 未配置 BotTokenFile 且环境变量缺失时的异常提示
            Environment.SetEnvironmentVariable(defaultEnvVar, null);
            var emptyCfg = new DeployerConfig();
            var emptyEx = Assert.Throws<InvalidOperationException>(
                () => emptyCfg.ResolveRequiredBotToken(defaultEnvVar));
            Assert.Contains("BotTokenFile", emptyEx.Message);
            Assert.Contains(defaultEnvVar, emptyEx.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(defaultEnvVar, null);
            Environment.SetEnvironmentVariable(customEnvVar, null);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
