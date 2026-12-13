using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Tests.TestSupport;

namespace Lunarium.Bot.Framework.Tests.Configuration;

public sealed class ConfigValidationTests
{
    [Fact]
    public void Validate_ValidConfig_ReturnsEmpty()
    {
        var config = new SampleConfig
        {
            Name = "ok",
            ChannelId = 1,
            Nested = new SampleNestedConfig { Limit = 10 },
        };

        Assert.Empty(ConfigValidation.Validate(config));
    }

    [Fact]
    public void Validate_PropertyError_FormatsMemberPathAndPunctuation()
    {
        var config = new SampleConfig
        {
            Name = "ok",
            ChannelId = 0,
            Nested = new SampleNestedConfig { Limit = 5 },
        };

        var errors = ConfigValidation.Validate(config);

        Assert.Contains("- ChannelId 必须是非0的雪花ID。", errors);
    }

    [Fact]
    public void Validate_ObjectLevelErrors_IncludeNestedPath()
    {
        var config = new SampleConfig
        {
            Name = string.Empty,
            ChannelId = 1,
            Nested = new SampleNestedConfig { Limit = 0 },
        };

        var errors = ConfigValidation.Validate(config);

        Assert.Contains("- Name Name 不能为空。", errors);
        Assert.Contains(errors, error => error.StartsWith("- Nested.Limit ", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ConfigValidation.Validate(null!));
    }

    [Fact]
    public void Check_Null_ReturnsPathOnlyError()
    {
        var result = Assert.Single(ConfigValidation.Check(null, nameof(SampleConfig.Nested)));

        Assert.Equal("不能为 null", result.ErrorMessage);
        Assert.Equal(nameof(SampleConfig.Nested), Assert.Single(result.MemberNames));
    }

    [Fact]
    public void Check_PrefixesNestedMemberNames()
    {
        var results = ConfigValidation.Check(new SampleNestedConfig { Limit = 0 }, "Nested").ToList();

        var result = Assert.Single(results);
        Assert.Equal("Nested.Limit", Assert.Single(result.MemberNames));
    }

    [Fact]
    public void CheckIdList_EmptyList_IsAllowed()
    {
        Assert.Empty(ConfigValidation.CheckIdList([], "Ids"));
    }

    [Fact]
    public void CheckIdList_Null_ReturnsError()
    {
        var result = Assert.Single(ConfigValidation.CheckIdList(null, "Ids"));

        Assert.Equal("不能为 null", result.ErrorMessage);
        Assert.Equal("Ids", Assert.Single(result.MemberNames));
    }

    [Fact]
    public void CheckIdList_ZeroItem_ReportsIndex()
    {
        var results = ConfigValidation.CheckIdList([10, 0, 30], "Ids").ToList();

        var result = Assert.Single(results);
        Assert.Contains("第 1 项", result.ErrorMessage);
        Assert.Equal("Ids", Assert.Single(result.MemberNames));
    }

    [Fact]
    public void CheckIdList_InvalidMemberName_Throws()
    {
        Assert.Throws<ArgumentException>(() => ConfigValidation.CheckIdList([], " ").ToList());
    }
}
