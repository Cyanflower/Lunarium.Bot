using Lunarium.Bot.Framework.AuthRuleEngine;

namespace Lunarium.Bot.Framework.Tests.AuthRuleEngine;

public sealed class MaintainerIdsTests
{
    [Fact]
    public void Build_CombinesDeployerAndMaintainer()
    {
        var ids = MaintainerIds.Build([10UL, 20UL], 30UL);

        Assert.Equal([10UL, 20UL, 30UL], ids.Order());
    }

    [Fact]
    public void Build_ZeroMaintainer_IsIgnored()
    {
        var ids = MaintainerIds.Build([10UL], 0UL);

        Assert.Equal([10UL], ids);
    }

    [Fact]
    public void Build_DuplicateMaintainer_IsDeduplicated()
    {
        var ids = MaintainerIds.Build([10UL, 20UL], 10UL);

        Assert.Equal(2, ids.Count);
        Assert.Contains(10UL, ids);
        Assert.Contains(20UL, ids);
    }

    [Fact]
    public void Build_NullDeployerIds_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => MaintainerIds.Build(null!, 10UL));
    }
}
