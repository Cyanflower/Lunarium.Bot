using System.Text;
using Discord;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.Framework;

namespace Lunarium.Bot.DataCenter.Utils;

/// <summary>
/// 数据分析展示卡片构建器（Components V2）。
/// 所有容器严格控制文本总字符数在 Discord 4000 字符上限以内（预算 3850）。
/// </summary>
public static class DisplayReportBuilder
{
    public const int MaxTotalTextLength = 3850;
    private const int MaxChannelHeadingLength = 120;

    public static Dictionary<string, MessageComponent> BuildForumReports(
        List<ForumData> forumInfos,
        DateTimeOffset? generatedAt = null)
    {
        var timestamp = generatedAt ?? DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var footer = $"-# 报告生成时间: {timestamp:yyyy-MM-dd HH:mm}";
        var reports = new Dictionary<string, MessageComponent>();

        foreach (var info in forumInfos)
        {
            var channelName = string.IsNullOrWhiteSpace(info.ChannelName) ? "未知分类" : info.ChannelName;
            var header = $"### 📊 {channelName.Slice(MaxChannelHeadingLength, "...")}";
            var body = BuildForumBody(info);

            var bodyBudget = Math.Max(0, MaxTotalTextLength - header.Length - footer.Length);
            if (body.Length > bodyBudget)
            {
                body = body.Slice(bodyBudget, "...");
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                body = "- 暂无统计数据。";
            }

            var component = new ComponentBuilderV2()
                .WithContainer(container =>
                {
                    container.WithAccentColor(Color.Blue);
                    container.WithTextDisplay(header);
                    container.WithSeparator();
                    container.WithTextDisplay(body);
                    container.WithSeparator();
                    container.WithTextDisplay(footer);
                })
                .Build();

            reports[channelName] = component;
        }

        return reports;
    }

    public static MessageComponent BuildSummaryIndex(
        DateTimeOffset reportDate,
        IReadOnlyList<(string Category, string JumpUrl)> items)
    {
        var header = $"## 📊 [{reportDate:yyyy-MM-dd}] 信息索引";
        var footer = "-# 每天定时更新，报告记录保存在本频道内，可通过搜索 [时间] 进行查找。";

        var bodyBuilder = new StringBuilder();
        if (items.Count == 0)
        {
            bodyBuilder.AppendLine("- 暂无报告链接。");
        }
        else
        {
            foreach (var (category, jumpUrl) in items)
            {
                bodyBuilder.AppendLine($"> - **{category}**: [点击跳转]({jumpUrl})");
            }
        }

        var body = bodyBuilder.ToString().TrimEnd();
        var bodyBudget = Math.Max(0, MaxTotalTextLength - header.Length - footer.Length);
        if (body.Length > bodyBudget)
        {
            body = body.Slice(bodyBudget, "...");
        }

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(Color.Blue);
                container.WithTextDisplay(header);
                container.WithSeparator();
                container.WithTextDisplay(body);
                container.WithSeparator();
                container.WithTextDisplay(footer);
            })
            .Build();
    }

    private static string BuildForumBody(ForumData info)
    {
        var descriptionBuilder = new StringBuilder();

        // --- 1. 帖子与回复概览 ---
        descriptionBuilder.AppendLine("📈 **帖子与回复概览**");
        descriptionBuilder.AppendLine($"- 总帖子数: {info.TotalPost:N0}");
        descriptionBuilder.AppendLine($"- 7日内新增: {info.PostAdd7d:N0}");
        descriptionBuilder.AppendLine($"- 24小时内新增: {info.PostAdd24h:N0}");
        descriptionBuilder.AppendLine();
        descriptionBuilder.AppendLine($"- 累计总回复: {info.TotalReply:N0}");
        descriptionBuilder.AppendLine($"- 7日内新增回复: {info.ReplyAdd7d:N0}");
        descriptionBuilder.AppendLine($"- 24小时内新增回复: {info.ReplyAdd24h:N0}");
        descriptionBuilder.AppendLine();

        // --- 2. 热门标签 ---
        descriptionBuilder.Append(FormatTopTagsSection("🔥 **热门标签 (近7日)**", info.TagData));
        descriptionBuilder.Append(FormatTopTagsSection("📜 **热门标签 (历史)**", info.TagDataHistory));
        descriptionBuilder.AppendLine();

        // --- 3. 焦点帖子 ---
        descriptionBuilder.AppendLine("🏆 **焦点帖子**");
        descriptionBuilder.Append(FormatTopPostsSection("🌟 **近期热门 (按回应)**", info.ReactionTop7d));
        descriptionBuilder.Append(FormatTopPostsSection("💬 **近期热门 (按回复)**", info.ReplyTop7d));
        descriptionBuilder.Append(FormatTopPostsSection("💎 **历史热门 (按回应)**", info.ReactionTopHistory));
        descriptionBuilder.Append(FormatTopPostsSection("📜 **历史热门 (按回复)**", info.ReplyTopHistory));

        return descriptionBuilder.ToString().TrimEnd();
    }

    private static string FormatTopPostsSection(string title, List<PostDisplayModel> posts)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title);
        if (posts is not null && posts.Count > 0)
        {
            int rank = 1;
            foreach (var post in posts)
            {
                var postTitle = post.Title is not null ? post.Title.Slice(50, "...") : "未知标题";
                postTitle = postTitle.Replace("[", "").Replace("]", "");
                sb.AppendLine($"{rank++}. [{postTitle}]({post.JumpUrl})\n  👍🏻: {post.ReactionCount:N0} / 💬: {post.ReplyCount:N0}");
            }
        }
        else
        {
            sb.AppendLine("- 暂无符合条件的帖子。");
        }

        return sb.ToString();
    }

    private static string FormatTopTagsSection(string title, Dictionary<TagData, int> tags)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title);
        if (tags is not null && tags.Count > 0)
        {
            int rank = 1;
            foreach (var tag in tags.OrderByDescending(kv => kv.Value))
            {
                sb.AppendLine($"{rank++}. `#{tag.Key.TagName}` (使用: {tag.Value:N0})");
            }
        }
        else
        {
            sb.AppendLine("- 暂无热门标签。");
        }

        return sb.ToString();
    }
}
