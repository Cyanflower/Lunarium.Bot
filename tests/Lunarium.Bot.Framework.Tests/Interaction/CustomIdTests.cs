using Lunarium.Bot.Framework.Interaction;

namespace Lunarium.Bot.Framework.Tests.Interaction;

public sealed class CustomIdTests
{
    [Fact]
    public void ToString_FormatsScopeActionSession()
    {
        var id = new CustomId("panel", "open", "abc123");

        Assert.Equal("panel:open:abc123", id.ToString());
    }

    [Fact]
    public void CreateIdString_MatchesConstructor()
    {
        Assert.Equal("panel:open:abc123", CustomId.CreateIdString("panel", "open", "abc123"));
    }

    [Fact]
    public void ImplicitStringConversion_ReturnsIdString()
    {
        string value = new CustomId("a", "b", "c");

        Assert.Equal("a:b:c", value);
    }

    [Theory]
    [InlineData("a:b", "c", "d")]
    [InlineData("a", "b:c", "d")]
    [InlineData("a", "b", "c:d")]
    public void Constructor_RejectsColonInAnySegment(string scope, string action, string sessionId)
    {
        Assert.Throws<ArgumentException>(() => new CustomId(scope, action, sessionId));
    }

    [Theory]
    [InlineData("", "b", "c")]
    [InlineData("a", "", "c")]
    [InlineData("a", "b", "")]
    [InlineData(" ", "b", "c")]
    public void Constructor_RejectsEmptyOrWhitespace(string scope, string action, string sessionId)
    {
        Assert.Throws<ArgumentException>(() => new CustomId(scope, action, sessionId));
    }

    [Fact]
    public void Constructor_AcceptsMaximumLength()
    {
        // scope + action + session + 2 个分隔符 = 100
        var sessionId = new string('x', 96);

        var id = new CustomId("a", "b", sessionId);

        Assert.Equal(100, id.ToString().Length);
    }

    [Fact]
    public void Constructor_RejectsOverlongId()
    {
        var sessionId = new string('x', 97);

        Assert.Throws<ArgumentException>(() => new CustomId("a", "b", sessionId));
    }
}
