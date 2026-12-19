using Lunarium.Bot.Moderation.Triage;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class TriageTextSanitizerTests
{
    [Fact]
    public void NormalizeSummary_PreservesSimpleMarkdown_AndSanitizesUnsafeContent()
    {
        var raw = "**【轻度取卡扫楼】**\r\n" +
                  "- 70 秒内跨 4 帖发送 <:Boost:1395280132754636841> @everyone <@123456789> [查看](https://evil.example) https://evil.example/a\r\n" +
                  "```csharp\r\n" +
                  "# 标题内容\r\n" +
                  "- 无互顶\r\n\r\n\r\n" +
                  "- 末尾";

        var normalized = TriageTextSanitizer.NormalizeSummary(raw);

        Assert.Contains("**【轻度取卡扫楼】**\n- 70 秒内跨 4 帖", normalized);
        Assert.Contains(":Boost:", normalized);
        Assert.DoesNotContain("everyone", normalized);
        Assert.Contains("查看", normalized);
        Assert.Contains("标题内容", normalized);
        Assert.DoesNotContain("<:Boost:", normalized);
        Assert.DoesNotContain("@everyone", normalized);
        Assert.DoesNotContain("<@123456789>", normalized);
        Assert.DoesNotContain("https://", normalized);
        Assert.DoesNotContain("```", normalized);
        Assert.DoesNotContain("csharp", normalized);
        Assert.DoesNotContain("\n#", normalized);
        Assert.DoesNotContain("\n\n\n", normalized);
        Assert.True(normalized.Split('\n').Length <= TriageTextSanitizer.SummaryMaxLines);
    }

    [Fact]
    public void NormalizeSummary_LimitsLineCountAndLength_WithEllipsis()
    {
        var manyLines = "**【标签】**\n" + string.Join("\n", Enumerable.Range(1, 8).Select(i => $"- 第 {i} 条事实"));
        var normalizedLines = TriageTextSanitizer.NormalizeSummary(manyLines);
        Assert.True(normalizedLines.Split('\n').Length <= TriageTextSanitizer.SummaryMaxLines);
        Assert.EndsWith("…", normalizedLines);

        var longSingleLine = "**【标签】** " + new string('长', TriageTextSanitizer.SummaryMaxLength + 80);
        var normalizedLong = TriageTextSanitizer.NormalizeSummary(longSingleLine);
        Assert.True(normalizedLong.Length <= TriageTextSanitizer.SummaryMaxLength);
        Assert.EndsWith("…", normalizedLong);
    }

    [Fact]
    public void ToPlainText_RemovesMarkdown_ForLogsAndReasons()
    {
        var raw = "**【轻度取卡扫楼】**\n- 70 秒内跨 4 帖\n- 无互顶 <@123456789> @here [原帖](https://evil.example)";
        var plain = TriageTextSanitizer.ToPlainText(raw, 200);

        Assert.Equal("【轻度取卡扫楼】 70 秒内跨 4 帖 无互顶 原帖", plain);
        Assert.DoesNotContain("**", plain);
        Assert.DoesNotContain("\n", plain);
        Assert.DoesNotContain("<@", plain);
        Assert.DoesNotContain("@here", plain);
        Assert.DoesNotContain("https://", plain);
    }
}
