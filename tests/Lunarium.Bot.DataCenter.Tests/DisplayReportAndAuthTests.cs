using Discord;
using Lunarium.Bot.DataCenter.AppInteractionService;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Utils;

namespace Lunarium.Bot.DataCenter.Tests;

public sealed class DisplayReportAndAuthTests
{
    private static List<string> ExtractAllTextDisplays(MessageComponent messageComponent)
    {
        var texts = new List<string>();
        Collect(messageComponent.Components, texts);
        return texts;
    }

    private static void Collect(IEnumerable<IMessageComponent> components, List<string> texts)
    {
        foreach (var component in components)
        {
            if (component is TextDisplayComponent td)
            {
                texts.Add(td.Content);
            }
            else if (component is ContainerComponent container)
            {
                Collect(container.Components, texts);
            }
            else if (component is SectionComponent section)
            {
                Collect(section.Components, texts);
            }
        }
    }

    [Fact]
    public void BuildForumReports_NormalData_BuildsContainerWithStatsTagsPostsAndFooter()
    {
        var generatedAt = new DateTimeOffset(2026, 12, 26, 6, 30, 0, TimeSpan.FromHours(8));
        var data = new List<ForumData>
        {
            new()
            {
                ChannelName = "作品区",
                TotalPost = 1234,
                PostAdd7d = 56,
                PostAdd24h = 7,
                TotalReply = 8901,
                ReplyAdd7d = 234,
                ReplyAdd24h = 45,
                TagData = new Dictionary<TagData, int>
                {
                    [new TagData { TagName = "原创" }] = 12,
                },
                TagDataHistory = new Dictionary<TagData, int>
                {
                    [new TagData { TagName = "完结" }] = 99,
                },
                ReactionTop7d =
                [
                    new PostDisplayModel
                    {
                        Title = "[精选] 测试帖子",
                        JumpUrl = "https://discord.com/channels/1/2/3",
                        ReactionCount = 42,
                        ReplyCount = 15,
                    },
                ],
            },
        };

        var reports = DisplayReportBuilder.BuildForumReports(data, generatedAt);
        Assert.Single(reports);
        Assert.True(reports.ContainsKey("作品区"));

        var texts = ExtractAllTextDisplays(reports["作品区"]);
        var combined = string.Join("\n", texts);

        Assert.Contains("### 📊 作品区", combined, StringComparison.Ordinal);
        Assert.Contains("1,234", combined, StringComparison.Ordinal);
        Assert.Contains("8,901", combined, StringComparison.Ordinal);
        Assert.Contains("`#原创` (使用: 12)", combined, StringComparison.Ordinal);
        Assert.Contains("`#完结` (使用: 99)", combined, StringComparison.Ordinal);
        Assert.Contains("[精选 测试帖子](https://discord.com/channels/1/2/3)", combined, StringComparison.Ordinal);
        Assert.Contains("报告生成时间: 2026-12-26 06:30", combined, StringComparison.Ordinal);
        Assert.True(texts.Sum(t => t.Length) <= DisplayReportBuilder.MaxTotalTextLength);
    }

    [Fact]
    public void BuildForumReports_EmptyAndNullFields_UsesFallbacksAndPlaceholders()
    {
        var reports = DisplayReportBuilder.BuildForumReports(
            [new ForumData { ChannelName = null }],
            new DateTimeOffset(2026, 12, 26, 6, 30, 0, TimeSpan.FromHours(8)));

        Assert.True(reports.ContainsKey("未知分类"));
        var combined = string.Join("\n", ExtractAllTextDisplays(reports["未知分类"]));

        Assert.Contains("### 📊 未知分类", combined, StringComparison.Ordinal);
        Assert.Contains("暂无热门标签", combined, StringComparison.Ordinal);
        Assert.Contains("暂无符合条件的帖子", combined, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildForumReports_OversizedData_ClampsTotalTextWithinBudget()
    {
        var bigPosts = Enumerable.Range(1, 80)
            .Select(i => new PostDisplayModel
            {
                Title = $"超级长的测试帖子标题用于触发长度限制检查_{i}_{new string('A', 60)}",
                JumpUrl = $"https://discord.com/channels/100000000000000000/200000000000000000/{i}",
                ReactionCount = i * 10,
                ReplyCount = i * 3,
            })
            .ToList();

        var bigTags = Enumerable.Range(1, 40)
            .ToDictionary(i => new TagData { TagName = $"标签_{i}_{new string('T', 20)}" }, i => i);

        var reports = DisplayReportBuilder.BuildForumReports(
            [
                new ForumData
                {
                    ChannelName = new string('区', 150),
                    TagData = bigTags,
                    TagDataHistory = bigTags,
                    ReactionTop7d = bigPosts,
                    ReplyTop7d = bigPosts,
                    ReactionTopHistory = bigPosts,
                    ReplyTopHistory = bigPosts,
                },
            ],
            new DateTimeOffset(2026, 12, 26, 6, 30, 0, TimeSpan.FromHours(8)));

        var texts = ExtractAllTextDisplays(reports.Single().Value);
        var totalLength = texts.Sum(t => t.Length);

        Assert.True(totalLength <= DisplayReportBuilder.MaxTotalTextLength, $"实际总字符数 {totalLength} 超出预算 {DisplayReportBuilder.MaxTotalTextLength}");
        Assert.Contains("...", string.Join("\n", texts), StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSummaryIndex_ContainsDateHeaderJumpLinksAndFooter()
    {
        var date = new DateTimeOffset(2026, 12, 26, 6, 30, 0, TimeSpan.FromHours(8));
        var component = DisplayReportBuilder.BuildSummaryIndex(
            date,
            [
                ("总概览", "https://discord.com/channels/1/2/10"),
                ("作品区", "https://discord.com/channels/1/2/11"),
            ]);

        var texts = ExtractAllTextDisplays(component);
        var combined = string.Join("\n", texts);

        Assert.Contains("## 📊 [2026-12-26] 信息索引", combined, StringComparison.Ordinal);
        Assert.Contains("**总概览**: [点击跳转](https://discord.com/channels/1/2/10)", combined, StringComparison.Ordinal);
        Assert.Contains("**作品区**: [点击跳转](https://discord.com/channels/1/2/11)", combined, StringComparison.Ordinal);
        Assert.Contains("每天定时更新", combined, StringComparison.Ordinal);
        Assert.True(texts.Sum(t => t.Length) <= DisplayReportBuilder.MaxTotalTextLength);

        var emptyComponent = DisplayReportBuilder.BuildSummaryIndex(date, []);
        var emptyCombined = string.Join("\n", ExtractAllTextDisplays(emptyComponent));
        Assert.Contains("暂无报告链接", emptyCombined, StringComparison.Ordinal);
    }

    [Fact]
    public void ScanProgressReporter_BuildComponent_HandlesEmptyAndClampsTail()
    {
        var empty = ScanProgressReporter.BuildComponent("同步扫描", Color.Blue, "");
        var emptyCombined = string.Join("\n", ExtractAllTextDisplays(empty));
        Assert.Contains("### 同步扫描", emptyCombined, StringComparison.Ordinal);
        Assert.Contains("正在执行", emptyCombined, StringComparison.Ordinal);

        var longBody = new string('X', 4000) + "TAIL_MARKER_123";
        var clamped = ScanProgressReporter.BuildComponent("同步扫描", Color.Green, longBody);
        var texts = ExtractAllTextDisplays(clamped);
        var combined = string.Join("\n", texts);

        Assert.Contains("TAIL_MARKER_123", combined, StringComparison.Ordinal);
        Assert.Contains("...\n", combined, StringComparison.Ordinal);
        Assert.True(texts.Sum(t => t.Length) <= 3900);
    }
}
