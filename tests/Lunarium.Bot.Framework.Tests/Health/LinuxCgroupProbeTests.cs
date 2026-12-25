using Lunarium.Bot.Framework.Health;

namespace Lunarium.Bot.Framework.Tests.Health;

public sealed class LinuxCgroupProbeTests
{
    [Fact]
    public void ParseSystemdUnitFromCgroup_ExtractsCgroupV2AppService()
    {
        const string content = "0::/user.slice/user-1000.slice/user@1000.service/app.slice/lunariumbot-ticket.service\n";
        Assert.Equal("lunariumbot-ticket.service", LinuxCgroupProbe.ParseSystemdUnitFromCgroup(content));
    }

    [Fact]
    public void ParseSystemdUnitFromCgroup_ExtractsCgroupV1AppService()
    {
        const string content = """
            12:pids:/user.slice/user-1000.slice
            1:name=systemd:/system.slice/lunarium-archive@prod.service
            """;

        Assert.Equal("lunarium-archive@prod.service", LinuxCgroupProbe.ParseSystemdUnitFromCgroup(content));
    }

    [Theory]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service")]
    [InlineData("0::/user.slice/user-1000.slice/session-42.scope")]
    [InlineData("0::/init.scope")]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/foo.service/child.scope")]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData("malformed-line")]
    public void ParseSystemdUnitFromCgroup_IgnoresNonAppUnits(string content)
    {
        Assert.Null(LinuxCgroupProbe.ParseSystemdUnitFromCgroup(content));
    }

    [Theory]
    [InlineData("lunariumbot-ticket.service", true)]
    [InlineData("lunarium.bot_archive@1.service", true)]
    [InlineData("user@1000.service", false)]
    [InlineData("bad unit.service", false)]
    [InlineData("../evil.service", false)]
    [InlineData("evil.service;whoami", false)]
    [InlineData("evil.scope", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidSystemdUnit_ValidatesWhitelist(string? unit, bool expected)
    {
        Assert.Equal(expected, LinuxCgroupProbe.IsValidSystemdUnit(unit));
    }

    [Fact]
    public void IsValidSystemdUnit_RejectsOverlongName()
    {
        var tooLong = new string('a', 125) + ".service";
        Assert.False(LinuxCgroupProbe.IsValidSystemdUnit(tooLong));
    }
}
