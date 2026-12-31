using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.StarHopping.Model;

namespace Lunarium.Bot.StarHopping.Tests;

public sealed class ConfigModelTests
{
    [Fact]
    public void GuildConfig_RejectsZeroSnowflakes()
    {
        var config = new GuildConfig
        {
            EntryPanelChannel = 0,
            StarLightRoleId = 0,
            StaffRoleIds = [1, 0],
        };

        var errors = ConfigValidation.Validate(config);

        Assert.Contains(errors, error => error.Contains(nameof(GuildConfig.EntryPanelChannel), StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains(nameof(GuildConfig.StarLightRoleId), StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains(nameof(GuildConfig.StaffRoleIds), StringComparison.Ordinal));
    }

    [Fact]
    public void GuildConfig_AcceptsValidValues()
    {
        var config = new GuildConfig
        {
            EntryPanelChannel = 100,
            StarLightRoleId = 200,
            StaffRoleIds = [300, 400],
            EntryPanelMessageId = 0,
        };

        Assert.Empty(ConfigValidation.Validate(config));
    }

    [Fact]
    public void GuildConfig_RejectsNullStaffRoleList()
    {
        var config = new GuildConfig
        {
            EntryPanelChannel = 100,
            StarLightRoleId = 200,
            StaffRoleIds = null!,
        };

        var results = config.Validate(new ValidationContext(config)).ToList();

        Assert.Contains(results, result => result.MemberNames.Contains(nameof(GuildConfig.StaffRoleIds)));
    }
}
