using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.Proto.Tests.Health;

public sealed class HealthProtoRoutesTests
{
    public static TheoryData<string> AllRoutes =>
    [
        HealthProtoRoutes.Register,
        HealthProtoRoutes.Heartbeat,
        HealthProtoRoutes.JobStart,
        HealthProtoRoutes.JobFinish,
        HealthProtoRoutes.Incident,
        HealthProtoRoutes.Shutdown,
        HealthProtoRoutes.Panel,
    ];

    [Fact]
    public void Routes_AreUnique()
    {
        string[] routes =
        [
            HealthProtoRoutes.Register,
            HealthProtoRoutes.Heartbeat,
            HealthProtoRoutes.JobStart,
            HealthProtoRoutes.JobFinish,
            HealthProtoRoutes.Incident,
            HealthProtoRoutes.Shutdown,
            HealthProtoRoutes.Panel,
        ];

        Assert.Equal(routes.Length, routes.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public void Routes_UseHealthPrefix(string route)
    {
        Assert.StartsWith("/api/health/", route, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public void Routes_DoNotEndWithSlash(string route)
    {
        Assert.False(route.EndsWith('/'));
    }

    [Fact]
    public void Routes_HaveExpectedValues()
    {
        Assert.Equal("/api/health/register", HealthProtoRoutes.Register);
        Assert.Equal("/api/health/heartbeat", HealthProtoRoutes.Heartbeat);
        Assert.Equal("/api/health/job/start", HealthProtoRoutes.JobStart);
        Assert.Equal("/api/health/job/finish", HealthProtoRoutes.JobFinish);
        Assert.Equal("/api/health/incident", HealthProtoRoutes.Incident);
        Assert.Equal("/api/health/shutdown", HealthProtoRoutes.Shutdown);
        Assert.Equal("/api/health/panel", HealthProtoRoutes.Panel);
        Assert.Equal(2000, HealthProtoLimits.MaxPanelDescriptionLength);
        Assert.Equal(12, HealthProtoLimits.MaxPanelFields);
        Assert.Equal(128, HealthProtoLimits.MaxPanelFieldNameLength);
        Assert.Equal(512, HealthProtoLimits.MaxPanelFieldValueLength);
        Assert.Equal(8, HealthProtoLimits.MaxPanelsPerBot);
    }

    [Fact]
    public void Truncate_HandlesBoundaryCases()
    {
        Assert.Null(HealthProtoLimits.Truncate(null, 10));
        Assert.Equal("abc", HealthProtoLimits.Truncate("abc", 3));
        Assert.Equal("abc", HealthProtoLimits.Truncate("abc", 10));
        Assert.Equal("ab…", HealthProtoLimits.Truncate("abcdef", 3));
        Assert.Equal(3, HealthProtoLimits.Truncate("abcdef", 3)!.Length);
        Assert.Equal("…", HealthProtoLimits.Truncate("abcdef", 1));
        Assert.Equal(string.Empty, HealthProtoLimits.Truncate("abcdef", 0));
    }
}
