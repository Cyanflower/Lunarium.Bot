using System.ComponentModel;

using Lunarium.Bot.Framework;

namespace Lunarium.Bot.Framework.Tests;

public sealed class TypeExtensionMethodTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Slice_ReturnsOriginalForBlankInput(string? value)
    {
        Assert.Equal(value, value!.Slice(10));
    }

    [Theory]
    [InlineData("abc", 3)]
    [InlineData("abc", 10)]
    public void Slice_ReturnsOriginalWhenNotOverLimit(string value, int maxLength)
    {
        Assert.Equal(value, value.Slice(maxLength));
    }

    [Fact]
    public void Slice_TruncatesAndAppendsDefaultSuffix()
    {
        Assert.Equal("abc...", "abcdefgh".Slice(6));
    }

    [Fact]
    public void Slice_UsesCustomSuffix()
    {
        Assert.Equal("abc~", "abcdefgh".Slice(4, "~"));
    }

    [Fact]
    public void Slice_ReturnsOriginalWhenSuffixWouldNotFit()
    {
        Assert.Equal("abcdefgh", "abcdefgh".Slice(3, "..."));
    }

    [Fact]
    public void ToDbIdAndBack_RoundTripsUnsignedLong()
    {
        const ulong original = 0x8000_0000_0000_0001UL;

        Assert.Equal(original, original.ToDbId().ToDiscordId());
    }

    [Fact]
    public void ToDbIdAndBack_RoundTripsUnsignedInt()
    {
        const uint original = 0x8000_0001U;

        Assert.Equal(original, original.ToDbId().ToDiscordId());
    }

    [Fact]
    public void ToDescription_UsesDescriptionAttribute()
    {
        Assert.Equal("第一项", SampleEnum.First.ToDescription());
        Assert.Equal("Second", SampleEnum.Second.ToDescription());
    }

    [Fact]
    public void Mentions_FormatIds()
    {
        Assert.Equal("<@&123>", 123UL.ToRoleMention());
        Assert.Equal("<@123>", 123UL.ToUserMention());
        Assert.Equal("<#123>", 123UL.ToChannelMention());
    }

    [Fact]
    public void Mentions_JoinLists()
    {
        ulong[] ids = [1, 2];

        Assert.Equal("<@&1>\n<@&2>", ids.JoinRoleMentions());
        Assert.Equal("<@1>,<@2>", ids.JoinUserMentions(","));
        Assert.Equal("<#1>\n<#2>", ids.JoinChannelMentions());
    }

    private enum SampleEnum
    {
        [Description("第一项")]
        First,
        Second,
    }
}
