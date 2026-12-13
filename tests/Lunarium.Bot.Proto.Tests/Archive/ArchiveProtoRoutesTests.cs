using Lunarium.Bot.Proto.Archive;

namespace Lunarium.Bot.Proto.Tests.Archive;

public sealed class ArchiveProtoRoutesTests
{
    public static TheoryData<string> AllRoutes =>
    [
        ArchiveProtoRoutes.PriorityAdd,
        ArchiveProtoRoutes.PriorityRemove,
        ArchiveProtoRoutes.ThreadLock,
        ArchiveProtoRoutes.ThreadUnlock,
    ];

    [Fact]
    public void Routes_AreUnique()
    {
        string[] routes =
        [
            ArchiveProtoRoutes.PriorityAdd,
            ArchiveProtoRoutes.PriorityRemove,
            ArchiveProtoRoutes.ThreadLock,
            ArchiveProtoRoutes.ThreadUnlock,
        ];

        Assert.Equal(routes.Length, routes.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public void Routes_UseArchivePrefix(string route)
    {
        Assert.StartsWith("/api/archive/", route, StringComparison.Ordinal);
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
        Assert.Equal("/api/archive/priority/add", ArchiveProtoRoutes.PriorityAdd);
        Assert.Equal("/api/archive/priority/remove", ArchiveProtoRoutes.PriorityRemove);
        Assert.Equal("/api/archive/lock", ArchiveProtoRoutes.ThreadLock);
        Assert.Equal("/api/archive/unlock", ArchiveProtoRoutes.ThreadUnlock);
    }
}
