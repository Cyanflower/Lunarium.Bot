using Lunarium.Bot.Framework.Configuration;

namespace Lunarium.Bot.Framework.Tests.Configuration;

public sealed class SnowflakeIdAttributeTests
{
    [Theory]
    [InlineData((ulong)1, true)]
    [InlineData((ulong)0, false)]
    [InlineData((uint)1, true)]
    [InlineData((uint)0, false)]
    [InlineData((long)1, true)]
    [InlineData((long)0, false)]
    [InlineData((long)-1, false)]
    [InlineData((int)1, true)]
    [InlineData((int)-1, false)]
    [InlineData((ushort)1, true)]
    [InlineData((byte)0, false)]
    public void IsValid_ChecksNumericSnowflake(object value, bool expected)
    {
        var attribute = new SnowflakeIdAttribute();

        Assert.Equal(expected, attribute.IsValid(value));
    }

    [Theory]
    [InlineData("123")]
    [InlineData(null)]
    public void IsValid_RejectsNonNumeric(object? value)
    {
        var attribute = new SnowflakeIdAttribute();

        Assert.False(attribute.IsValid(value));
    }
}
