using System.Globalization;

namespace Lunarium.Bot.Framework.Tests;

public sealed class DurationParserTests
{
    [Fact]
    public void TryParse_Empty_IsPermanent()
    {
        Assert.True(DurationParser.TryParse(null, out var duration, out var error));
        Assert.Null(duration);
        Assert.Equal(string.Empty, error);

        Assert.True(DurationParser.TryParse("   ", out duration, out error));
        Assert.Null(duration);
    }

    [Theory]
    [InlineData("30m", 30 * 60)]
    [InlineData("12h", 12 * 60 * 60)]
    [InlineData("7d", 7 * 24 * 60 * 60)]
    [InlineData("2w", 2 * 7 * 24 * 60 * 60)]
    [InlineData("1d12h", 36 * 60 * 60)]
    [InlineData("1W2D3H4M", (7 + 2) * 24 * 60 * 60 + 3 * 60 * 60 + 4 * 60)]
    public void TryParse_ValidDuration_ReturnsExpected(string raw, long expectedSeconds)
    {
        Assert.True(DurationParser.TryParse(raw, out var duration, out var error));
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), duration);
        Assert.Equal(string.Empty, error);
    }

    [Theory]
    [InlineData("1y")]
    [InlineData("1d 12h")]
    [InlineData("0m")]
    [InlineData("-1h")]
    [InlineData("3651d")]
    [InlineData("abc")]
    public void TryParse_InvalidDuration_ReturnsFalse(string raw)
    {
        Assert.False(DurationParser.TryParse(raw, out var duration, out var error));
        Assert.Null(duration);
        Assert.NotEqual(string.Empty, error);
    }

    [Fact]
    public void TryParse_Boundaries_AreAccepted()
    {
        Assert.True(DurationParser.TryParse("1m", out var min, out _));
        Assert.Equal(TimeSpan.FromMinutes(1), min);

        Assert.True(DurationParser.TryParse("3650d", out var max, out _));
        Assert.Equal(TimeSpan.FromDays(3650), max);
    }

    [Fact]
    public void TryParse_UnitParsing_IsCultureInvariant()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.True(DurationParser.TryParse("1d12h", out var duration, out _));
            Assert.Equal(TimeSpan.FromHours(36), duration);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
