using System.Text.Json;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Logging;
using Npgsql;

namespace Lunarium.Bot.DataCenter.Tests;

public sealed class DataCenterConfigTests
{
    private static ILogger CreateLogger() =>
        new LoggerBuilder().SetLoggerName($"DataCenterTests-{Guid.NewGuid():N}").Build();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Lunarium.Bot.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("未找到仓库根目录 Lunarium.Bot.slnx");
    }

    private static DataCenterConfig CreateValidConfig() => new()
    {
        DeployerConfig = new DeployerConfig
        {
            DeployerIds = [100000000000000001UL],
            PrimaryMaintainerId = 100000000000000001UL,
            LogChannelId = 100000000000000002UL,
            BotTokenEnvVar = DataCenterConfig.DefaultBotTokenEnvVar,
        },
        Database = new DatabaseConfig
        {
            Host = "127.0.0.1",
            Port = 52001,
            Database = "LunariumBot.NET.DB",
            Username = "LunariumBot.NET",
            PasswordEnvVar = "DATACENTER_TEST_DB_PASSWORD",
            SslMode = "Require",
        },
        GuildConfigs = new Dictionary<ulong, DataCenterGuildConfig>
        {
            [100000000000000010UL] = new()
            {
                AdminRoleIds = [100000000000000011UL],
                EnableScan = true,
                ValidChannels = new Dictionary<string, ulong>
                {
                    ["作品区"] = 100000000000000020UL,
                },
                Analysis = new GuildAnalysisConfig
                {
                    DashboardChannelId = 100000000000000030UL,
                    CategoryChannels = new Dictionary<string, ulong>
                    {
                        ["分类A"] = 100000000000000040UL,
                    },
                },
            },
        },
        CreditConfig = new CreditConfig
        {
            ForMessage = new CreditLevelSettings { Level1 = 1, Level2 = 2, Level3 = 3 },
            ForThread = new CreditLevelSettings { Level1 = 5, Level2 = 10, Level3 = 15 },
            ForUpdate = new CreditLevelSettings { Level1 = 3, Level2 = 6, Level3 = 9 },
            ChannelFactor = new Dictionary<ulong, int>
            {
                [100000000000000020UL] = 2,
            },
        },
    };

    [Fact]
    public void Template_DeserializesStrictly_RejectsZeroPlaceholders_AndPassesWithRealIds()
    {
        var templatePath = Path.Combine(
            FindRepoRoot(),
            "src",
            "Lunarium.Bot.DataCenter",
            "appsettings.template.json");

        Assert.True(File.Exists(templatePath), $"未找到模板文件: {templatePath}");
        var config = JsonSerializer.Deserialize<DataCenterConfig>(
            File.ReadAllText(templatePath),
            JsonConfigOptions.Read);

        Assert.NotNull(config);
        Assert.Equal(DataCenterConfig.DefaultBotTokenEnvVar, config.DeployerConfig.BotTokenEnvVar);
        Assert.Equal(52001, config.Database.Port);
        Assert.Equal("Require", config.Database.SslMode);
        Assert.True(config.EnableUrlRefreshJob);

        // 模板里的 0 占位符必须被严格校验拦下
        var templateErrors = ConfigLoader<DataCenterConfig>.Validate(config);
        Assert.NotEmpty(templateErrors);
        Assert.Contains(templateErrors, e => e.Contains("GuildConfigs", StringComparison.Ordinal));

        var valid = CreateValidConfig();
        Assert.True(valid.EnableUrlRefreshJob);
        Assert.Empty(ConfigLoader<DataCenterConfig>.Validate(valid));

        var disabledJson = JsonSerializer.Serialize(valid, JsonConfigOptions.Write)
            .Replace("\"EnableUrlRefreshJob\": true", "\"EnableUrlRefreshJob\": false", StringComparison.Ordinal);
        var disabled = JsonSerializer.Deserialize<DataCenterConfig>(disabledJson, JsonConfigOptions.Read);
        Assert.NotNull(disabled);
        Assert.False(disabled!.EnableUrlRefreshJob);
        Assert.Empty(ConfigLoader<DataCenterConfig>.Validate(disabled));
    }

    [Fact]
    public void Validation_RejectsInvalidDatabaseFiltersGuildAndCreditConfigs()
    {
        var bad = CreateValidConfig();
        bad.Database.Host = "";
        bad.Database.Port = 0;
        bad.Database.SslMode = "NotAMode";
        bad.Database.MaxPoolSize = 999;
        bad.ScanFilters.ExcludeChannelIds.Add(0);
        bad.CreditConfig.ChannelFactor[0] = 2;
        bad.GuildConfigs[100000000000000010UL].ValidChannels[""] = 0;
        bad.GuildConfigs[100000000000000010UL].Analysis!.DashboardChannelId = 0;
        bad.GuildConfigs[100000000000000010UL].Analysis!.CategoryChannels["空"] = 0;

        var errors = ConfigLoader<DataCenterConfig>.Validate(bad);
        Assert.Contains(errors, e => e.Contains("Database.Host", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Database.Port", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("SslMode", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("MaxPoolSize", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ExcludeChannelIds", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ChannelFactor", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ValidChannels", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("DashboardChannelId", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("CategoryChannels", StringComparison.Ordinal));

        var emptyGuilds = CreateValidConfig();
        emptyGuilds.GuildConfigs.Clear();
        Assert.Contains(
            ConfigLoader<DataCenterConfig>.Validate(emptyGuilds),
            e => e.Contains("至少需要配置一个服务器", StringComparison.Ordinal));
    }

    [Fact]
    public void DatabaseConfig_BuildConnectionString_PrefersPasswordFileOverEnv_AndThrowsWhenMissing()
    {
        var envName = $"DC_TEST_DB_PW_{Guid.NewGuid():N}";
        var dir = Path.Combine(Path.GetTempPath(), $"dc-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var secretPath = Path.Combine(dir, "db.secret");
        File.WriteAllText(secretPath, "file-secret-pw\n");

        try
        {
            Environment.SetEnvironmentVariable(envName, "env-secret-pw");

            // PasswordFile 优先于环境变量
            var fromFile = new DatabaseConfig
            {
                Host = "127.0.0.1",
                Port = 52001,
                Database = "LunariumBot.NET.DB",
                Username = "LunariumBot.NET",
                PasswordFile = secretPath,
                PasswordEnvVar = envName,
                SslMode = "Require",
            };
            var csFile = new NpgsqlConnectionStringBuilder(fromFile.BuildConnectionString());
            Assert.Equal("file-secret-pw", csFile.Password);
            Assert.Equal(SslMode.Require, csFile.SslMode);
            Assert.Equal("Lunarium.Bot.DataCenter", csFile.ApplicationName);

            // 文件不存在时回落环境变量
            var fromEnv = new DatabaseConfig
            {
                PasswordFile = Path.Combine(dir, "missing.secret"),
                PasswordEnvVar = envName,
                SslMode = "Disable",
            };
            var csEnv = new NpgsqlConnectionStringBuilder(fromEnv.BuildConnectionString());
            Assert.Equal("env-secret-pw", csEnv.Password);
            Assert.Equal(SslMode.Disable, csEnv.SslMode);

            // 两者均缺失时抛明确异常
            Environment.SetEnvironmentVariable(envName, null);
            var missing = new DatabaseConfig
            {
                PasswordFile = Path.Combine(dir, "missing.secret"),
                PasswordEnvVar = envName,
            };
            Assert.Throws<InvalidOperationException>(() => missing.BuildConnectionString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ConfigLoader_ComputesImmutableDerivedSets_ReloadsSafely_UpdatesAtomically_AndConfiguresCredit()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dc-loader-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var cfgPath = Path.Combine(dir, "appsettings.json");
        var logger = CreateLogger();

        try
        {
            var initial = CreateValidConfig();
            initial.GuildConfigs[100000000000000050UL] = new DataCenterGuildConfig
            {
                EnableScan = false,
                ValidChannels = new Dictionary<string, ulong>
                {
                    ["禁用扫描频道"] = 100000000000000055UL,
                },
            };
            File.WriteAllText(cfgPath, JsonSerializer.Serialize(initial, JsonConfigOptions.Write));

            var loader = new DataCenterConfigLoader(logger, cfgPath);

            Assert.Equal(2, loader.DeployGuildIds.Count);
            Assert.Single(loader.ScanGuildIds);
            Assert.Contains(100000000000000010UL, loader.ScanGuildIds);
            Assert.DoesNotContain(100000000000000050UL, loader.ScanGuildIds);
            Assert.Contains(100000000000000020UL, loader.ValidChannelSet);
            Assert.DoesNotContain(100000000000000055UL, loader.ValidChannelSet);
            Assert.Contains(100000000000000040UL, loader.AnalysisChannelSet);

            // Credit 计算验证（默认因数 1，命中 ChannelFactor 因数 2）
            Assert.Equal(1, Credit.ForMessage(CreditLevel.Level1));
            Assert.Equal(2, Credit.ForMessage(CreditLevel.Level1, 100000000000000020UL));
            Assert.Equal(20, Credit.ForThread(CreditLevel.Level2, 100000000000000020UL));
            Assert.Equal(9, Credit.ForUpdate(CreditLevel.Level3, 999UL));

            // 原子写回 + 派生集合刷新
            var oldValidRef = loader.ValidChannelSet;
            var updateErrors = loader.TryUpdate(cfg =>
            {
                cfg.GuildConfigs[100000000000000010UL].ValidChannels["新频道"] = 100000000000000021UL;
                cfg.CreditConfig.ChannelFactor[100000000000000020UL] = 3;
            });
            Assert.Empty(updateErrors);
            Assert.DoesNotContain(100000000000000021UL, oldValidRef); // 原快照保持不可变
            Assert.Contains(100000000000000021UL, loader.ValidChannelSet);
            Assert.Equal(3, Credit.ForMessage(CreditLevel.Level1, 100000000000000020UL));

            // 磁盘修改 + ReloadWithSummary 报告变更数
            var edited = loader.Value;
            edited.GuildConfigs[100000000000000010UL].Analysis!.CategoryChannels["分类B"] = 100000000000000041UL;
            File.WriteAllText(cfgPath, JsonSerializer.Serialize(edited, JsonConfigOptions.Write));
            var (ok, msg) = loader.ReloadWithSummary();
            Assert.True(ok);
            Assert.Contains("分析频道: 移除 0 个, 添加 1 个", msg, StringComparison.Ordinal);
            Assert.Contains(100000000000000041UL, loader.AnalysisChannelSet);

            // 非法文件热重载失败必须保留旧配置
            File.WriteAllText(cfgPath, "{ \"unknownField\": 123 }");
            var (badOk, _) = loader.ReloadWithSummary();
            Assert.False(badOk);
            Assert.Contains(100000000000000041UL, loader.AnalysisChannelSet);
        }
        finally
        {
            if (logger is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }
}
