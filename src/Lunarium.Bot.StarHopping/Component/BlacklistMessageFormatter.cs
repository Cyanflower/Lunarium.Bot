using Lunarium.Bot.StarHopping.Model;

namespace Lunarium.Bot.StarHopping.Component;

/// <summary>黑名单拦截提示的统一文本格式。</summary>
public static class BlacklistMessageFormatter
{
    /// <summary>格式化黑名单提示；原因经换行/反引号净化后放入行内代码，避免 Markdown 注入。</summary>
    public static string Format(BlacklistEntry entry, string action)
    {
        var expiry = entry.ExpiresAtUtc is { } expiresAt
            ? $"<t:{expiresAt.ToUnixTimeSeconds()}:f>（<t:{expiresAt.ToUnixTimeSeconds()}:R>）"
            : "永久";
        var reason = string.IsNullOrWhiteSpace(entry.Reason) ? "未填写原因" : entry.Reason;
        var safeReason = reason.ReplaceLineEndings(" ").Replace("`", "'").Trim();

        return $"""
        你已被列入黑名单，暂时无法{action}。
        - 原因: `{safeReason}`
        - 到期时间: {expiry}
        """;
    }
}
