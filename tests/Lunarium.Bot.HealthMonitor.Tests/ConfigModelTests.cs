using System.Text.Json;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class ConfigModelTests
{
    [Fact]
    public void AppsettingsTemplate_LoadsAndValidatesWithStrictJson()
    {
        var repoRoot = FindRepoRoot();
        var templatePath = Path.Combine(
            repoRoot,
            "src",
            "Lunarium.Bot.HealthMonitor",
            "appsettings.template.json");

        Assert.True(File.Exists(templatePath), $"未找到模板文件: {templatePath}");

        var json = File.ReadAllText(templatePath);
        var config = JsonSerializer.Deserialize<HealthMonitorConfig>(json, JsonConfigOptions.Read);
        Assert.NotNull(config);

        Assert.False(config.HealthConfig.Enabled);
        Assert.NotNull(config.RpcConfig.Local);
        Assert.True(config.RpcConfig.Local.Enabled);
        Assert.Equal(HealthMonitorConfig.DefaultRpcPort, config.RpcConfig.Local.Port);
        Assert.Equal(15, config.MonitorOptions.HeartbeatIntervalSeconds);
        Assert.Equal(45, config.MonitorOptions.HeartbeatTimeoutSeconds);
        Assert.Equal(90, config.MonitorOptions.ShutdownGraceSeconds);
        Assert.Equal(10, config.MonitorOptions.EvaluateIntervalSeconds);
        Assert.Equal(60, config.MonitorOptions.SystemSampleIntervalSeconds);
        Assert.Equal(180, config.MonitorOptions.DashboardRefreshSeconds);
        Assert.Equal(20, config.MonitorOptions.JobHistoryCapacity);
        Assert.Equal(20, config.MonitorOptions.IncidentHistoryCapacity);
        Assert.Equal(10, config.MonitorOptions.IncidentDedupeMinutes);
        Assert.True(config.MonitorOptions.EnableSystemdProbe);
        Assert.Equal("/", config.MonitorOptions.DiskMountPath);
        Assert.Null(config.GuildConfigs[0UL].MaintainerRoleIds);
        Assert.Null(config.GuildConfigs[0UL].MaintainerIds);

        // 模板里的 0 占位符会被严格 Snowflake 校验拦住；填入真实 ID 后校验应全部通过
        var templateErrors = ConfigLoader<HealthMonitorConfig>.Validate(config);
        Assert.Equal(4, templateErrors.Count);
        Assert.All(templateErrors, e => Assert.Contains("0", e));

        config.DeployerConfig.DeployerIds = [100000000000000001UL];
        config.GuildConfigs = new Dictionary<ulong, GuildConfig>
        {
            [100000000000000002UL] = new()
            {
                DashboardChannelId = 100000000000000003UL,
                AlertChannelId = 100000000000000004UL,
            },
        };
        Assert.Empty(ConfigLoader<HealthMonitorConfig>.Validate(config));
    }

    [Fact]
    public void MonitorOptions_ValidatesBoundsAndCrossFieldTimeoutRule()
    {
        var invalid = new HealthMonitorConfig
        {
            RpcConfig = new RpcConfig
            {
                Local = new LocalRpcServerConfig { Enabled = true, Host = "127.0.0.1", Port = 52000 },
            },
            MonitorOptions = new MonitorOptions
            {
                HeartbeatIntervalSeconds = 20,
                HeartbeatTimeoutSeconds = 30, // < 20 * 2
                ShutdownGraceSeconds = 5,
                EvaluateIntervalSeconds = 2,
                SystemSampleIntervalSeconds = 5,
                DashboardRefreshSeconds = 5,
                JobHistoryCapacity = 0,
                IncidentHistoryCapacity = 300,
                IncidentDedupeMinutes = 0,
                DiskMountPath = "   ",
            },
        };

        var errors = ConfigLoader<HealthMonitorConfig>.Validate(invalid);

        Assert.Contains(errors, e => e.Contains("MonitorOptions.HeartbeatTimeoutSeconds") && e.Contains("2 倍"));
        Assert.Contains(errors, e => e.Contains("MonitorOptions.ShutdownGraceSeconds"));
        Assert.Contains(errors, e => e.Contains("MonitorOptions.EvaluateIntervalSeconds"));
        Assert.Contains(errors, e => e.Contains("MonitorOptions.SystemSampleIntervalSeconds"));
        Assert.Contains(errors, e => e.Contains("MonitorOptions.DashboardRefreshSeconds"));
        Assert.Contains(errors, e => e.Contains("MonitorOptions.JobHistoryCapacity"));
        Assert.Contains(errors, e => e.Contains("MonitorOptions.IncidentHistoryCapacity"));
        Assert.Contains(errors, e => e.Contains("MonitorOptions.IncidentDedupeMinutes"));
        Assert.Contains(errors, e => e.Contains("MonitorOptions.DiskMountPath"));
    }

    [Fact]
    public void GuildConfig_ValidatesNullableMaintainerArrays()
    {
        var config = new HealthMonitorConfig
        {
            GuildConfigs = new Dictionary<ulong, GuildConfig>
            {
                [100000000000000002UL] = new()
                {
                    DashboardChannelId = 100000000000000003UL,
                    AlertChannelId = 100000000000000004UL,
                    MaintainerRoleIds = null,
                    MaintainerIds = null,
                },
            },
        };
        Assert.Empty(ConfigLoader<HealthMonitorConfig>.Validate(config));

        config.GuildConfigs[100000000000000002UL].MaintainerRoleIds = [];
        config.GuildConfigs[100000000000000002UL].MaintainerIds = [];
        Assert.Empty(ConfigLoader<HealthMonitorConfig>.Validate(config));

        config.GuildConfigs[100000000000000002UL].MaintainerRoleIds = [100000000000000005UL, 100000000000000006UL];
        config.GuildConfigs[100000000000000002UL].MaintainerIds = [100000000000000007UL];
        Assert.Empty(ConfigLoader<HealthMonitorConfig>.Validate(config));

        config.GuildConfigs[100000000000000002UL].MaintainerRoleIds = [100000000000000005UL, 0UL];
        config.GuildConfigs[100000000000000002UL].MaintainerIds = [0UL];
        var errors = ConfigLoader<HealthMonitorConfig>.Validate(config);
        Assert.Contains(errors, e => e.Contains("MaintainerRoleIds") && e.Contains("第 1 项"));
        Assert.Contains(errors, e => e.Contains("MaintainerIds") && e.Contains("第 0 项"));
    }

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

        throw new DirectoryNotFoundException("无法定位仓库根目录 Lunarium.Bot.slnx。");
    }
}
