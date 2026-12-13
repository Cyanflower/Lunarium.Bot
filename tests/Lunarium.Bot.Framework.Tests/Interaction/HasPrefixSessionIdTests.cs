using Lunarium.Bot.Framework.Interaction;

namespace Lunarium.Bot.Framework.Tests.Interaction;

public sealed class HasPrefixSessionIdTests
{
    [Fact]
    public void TryParse_SplitsOnFirstSeparator()
    {
        var result = HasPrefixSessionId.TryParse("ticket|abc123");

        Assert.NotNull(result);
        Assert.Equal("ticket", result.Prefix);
        Assert.Equal("abc123", result.SessionId);
    }

    [Fact]
    public void TryParse_KeepsSeparatorInsideSessionId()
    {
        var result = HasPrefixSessionId.TryParse("ticket|abc|def");

        Assert.NotNull(result);
        Assert.Equal("ticket", result.Prefix);
        Assert.Equal("abc|def", result.SessionId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc123")]
    public void TryParse_ReturnsNullForMissingSeparator(string? id)
    {
        Assert.Null(HasPrefixSessionId.TryParse(id!));
    }

    [Fact]
    public void TryParse_AllowsEmptyPrefix()
    {
        var result = HasPrefixSessionId.TryParse("|abc");

        Assert.NotNull(result);
        Assert.Equal(string.Empty, result.Prefix);
        Assert.Equal("abc", result.SessionId);
    }

    [Fact]
    public void TryParse_AllowsEmptySessionId()
    {
        var result = HasPrefixSessionId.TryParse("abc|");

        Assert.NotNull(result);
        Assert.Equal("abc", result.Prefix);
        Assert.Equal(string.Empty, result.SessionId);
    }
}
