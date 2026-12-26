using System.Globalization;
using System.Text.RegularExpressions;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>单档默认处罚规格（严格对应《论坛防刷屏与反恶意顶帖规则》处罚阶梯表）。</summary>
public readonly record struct TierSpec(
    int Tier,
    int? TimeoutMinutes,
    ThreadEnforcementAction OpThreadAction,
    int? OpThreadDurationMinutes,
    bool ShouldPublicize,
    string NextEscalationHint,
    bool RequiresManualPermissionReview);

/// <summary>最终落地的处罚参数（合并档位默认 + 可选管理员自定义覆盖）。</summary>
public sealed record ResolvedPunishmentPlan
{
    public required int Tier { get; init; }
    public required bool ApplyOpThreadPenalty { get; init; }
    public required bool IsReminderOnly { get; init; }
    public int? TimeoutMinutes { get; init; }
    public required ThreadEnforcementAction ThreadAction { get; init; }
    public int? ThreadDurationMinutes { get; init; }
    public required bool ShouldPublicize { get; init; }
    public required bool RequiresManualPermissionReview { get; init; }
    public required string NextEscalationHint { get; init; }
    public string? CustomOverrideNote { get; init; }
}

/// <summary>
/// 8 档处罚阶梯映射、自定义时长/帖子动作解析与多帖子目标解析。
/// </summary>
public static class PunishmentTierTable
{
    /// <summary>处罚阶梯最高档位（第 8 档及以上按第 8 档处理）。</summary>
    public const int MaxTier = 8;

    /// <summary>仅发送温和提醒并记账（不禁言、不归档、不公示）的最高档位（第 1~3 档）。</summary>
    public const int ReminderOnlyMaxTier = 3;

    /// <summary>Discord 原生 Timeout 最大上限（28 天）。</summary>
    public const int MaxDiscordTimeoutMinutes = 28 * 24 * 60;

    /// <summary>Archive RPC 优先归档/锁帖时长上限（3650 天）。</summary>
    public const int MaxThreadDurationMinutes = 3650 * 24 * 60;

    private static readonly Regex MentionRegex = new(@"^<#(?<id>\d+)>$", RegexOptions.Compiled);

    private static readonly Regex UrlRegex = new(
        @"^https?://(?:(?:ptb|canary)\.)?(?:discord\.com|discordapp\.com)/channels/(?<guild>\d+)/(?<thread>\d+)(?:/\d+)?/?(?:\?[^#]*)?(?:#.*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DurationSegmentRegex = new(
        @"(?<value>\d+)(?<unit>[mhdw])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>根据档位（超出 8 按第 8 档）返回新试行规范默认规格。</summary>
    public static TierSpec GetSpec(int tier)
    {
        var clamped = Math.Clamp(tier, 1, MaxTier);
        return clamped switch
        {
            1 => new TierSpec(1, null, ThreadEnforcementAction.None, null, false, "前 3 次都会以温和提醒为主；如果短期内满 3 次后仍持续触发，第 4 次起才会进入 1 小时禁言。", false),
            2 => new TierSpec(2, null, ThreadEnforcementAction.None, null, false, "目前还有 1 次提醒缓冲；如果满 3 次后再次触发，第 4 次起将会进入 1 小时禁言并公示。", false),
            3 => new TierSpec(3, null, ThreadEnforcementAction.None, null, false, "温和提醒次数已满，如果接下来再次触发，将会进入 **1 小时禁言** 并发布处罚公示（若涉及本人帖子的自顶情形，相关帖子也会被优先归档）。", false),
            4 => new TierSpec(4, 1 * 60, ThreadEnforcementAction.PriorityArchive, 12 * 60, true, "下次违规将禁言 6 小时", false),
            5 => new TierSpec(5, 6 * 60, ThreadEnforcementAction.PriorityArchive, 24 * 60, true, "下次违规将禁言 12 小时", false),
            6 => new TierSpec(6, 12 * 60, ThreadEnforcementAction.PriorityArchive, 48 * 60, true, "下次违规将禁言 18 小时", false),
            7 => new TierSpec(7, 18 * 60, ThreadEnforcementAction.ThreadLock, 24 * 60, true, "下次违规将禁言 24 小时并人工复核", false),
            _ => new TierSpec(8, 24 * 60, ThreadEnforcementAction.ThreadLock, 72 * 60, true, "再次违规将视情况累加时长或封禁", true),
        };
    }

    /// <summary>
    /// 计算疑似脚本案件的专属跳级推荐档位（3 → 4 → 6 → 8）：
    /// <list type="bullet">
    /// <item>无脚本前科且常规活跃违规 &lt; 3 次：第 3 档（温和提醒满额上限）</item>
    /// <item>有脚本前科或常规活跃违规 == 3 次：第 4 档（禁言 1h + OP 归档 12h）</item>
    /// <item>已有最高级别 &gt;= 4（或活跃次数 &gt;= 4）：第 6 档（禁言 12h + OP 归档 48h）</item>
    /// <item>已有最高级别 &gt;= 6（或活跃次数 &gt;= 6）：第 8 档（禁言 24h + OP 锁帖 72h + 人工复核）</item>
    /// </list>
    /// </summary>
    public static int ResolveScriptRecommendedTier(
        UserViolationStatus userStatus,
        ScriptPenaltyStatus? scriptStatus)
    {
        var activeMaxTier = userStatus.ActiveRecords.Count > 0
            ? userStatus.ActiveRecords.Max(r => r.EffectiveTier)
            : 0;
        var maxScriptTier = scriptStatus?.MaxEffectiveTier ?? 0;
        var existingMaxTier = Math.Max(activeMaxTier, maxScriptTier);

        if (existingMaxTier >= 6 || userStatus.ActiveStreakCount >= 6)
        {
            return 8;
        }

        if (existingMaxTier >= 4 || userStatus.ActiveStreakCount >= 4)
        {
            return 6;
        }

        if ((scriptStatus?.ActiveRecordCount ?? 0) > 0 || userStatus.ActiveStreakCount == 3)
        {
            return 4;
        }

        return 3;
    }

    /// <summary>统一计算单据推荐档位（脚本案件自动走 3→4→6→8 跳级规则）。</summary>
    public static int ResolveRecommendedTier(
        ModerationCase modCase,
        UserViolationStatus userStatus,
        ScriptPenaltyStatus? scriptStatus = null) =>
        modCase.IsScriptCase()
            ? ResolveScriptRecommendedTier(userStatus, scriptStatus)
            : userStatus.RecommendedTier;

    /// <summary>组合档位默认值与管理员可选自定义覆盖，生成最终处罚计划。</summary>
    public static ResolvedPunishmentPlan ResolvePlan(
        int tier,
        bool applyOpThreadPenalty,
        int? customTimeoutMinutes = null,
        bool disableTimeout = false,
        ThreadEnforcementAction? customThreadAction = null,
        int? customThreadDurationMinutes = null,
        bool customThreadPermanent = false)
    {
        var spec = GetSpec(tier);
        var overrideNotes = new List<string>(2);

        int? timeoutMinutes;
        bool isReminderOnly;

        if (disableTimeout)
        {
            timeoutMinutes = null;
            // 仅本身为提醒档（第 1~3 档）时保持「提醒 + 记账」；第 4~8 档覆盖禁言为 0 时直接跳过禁言，不再误发提醒 DM。
            isReminderOnly = spec.TimeoutMinutes is null;
            overrideNotes.Add(isReminderOnly ? "保持仅提醒/不禁言" : "禁言已覆盖跳过（不禁言）");
        }
        else if (customTimeoutMinutes is { } customTo)
        {
            timeoutMinutes = Math.Clamp(customTo, 1, MaxDiscordTimeoutMinutes);
            isReminderOnly = false;
            overrideNotes.Add($"禁言覆盖为 {FormatMinutes(timeoutMinutes.Value)}");
        }
        else
        {
            timeoutMinutes = spec.TimeoutMinutes;
            isReminderOnly = timeoutMinutes is null;
        }

        ThreadEnforcementAction threadAction;
        int? threadDurationMinutes;
        var effectiveOpThread = applyOpThreadPenalty;

        if (customThreadAction is { } customAct)
        {
            threadAction = customAct;
            effectiveOpThread = customAct != ThreadEnforcementAction.None;
            if (customAct == ThreadEnforcementAction.None)
            {
                threadDurationMinutes = null;
                overrideNotes.Add("帖处理覆盖为不处理");
            }
            else if (customThreadPermanent)
            {
                threadDurationMinutes = null;
                overrideNotes.Add($"帖处理覆盖为 {FormatThreadAction(customAct)}（永久）");
            }
            else
            {
                threadDurationMinutes = customThreadDurationMinutes ?? spec.OpThreadDurationMinutes;
                overrideNotes.Add($"帖处理覆盖为 {FormatThreadAction(customAct)} {FormatDurationOrPermanent(threadDurationMinutes)}");
            }
        }
        else if (applyOpThreadPenalty)
        {
            threadAction = spec.OpThreadAction;
            if (customThreadPermanent)
            {
                threadDurationMinutes = null;
                overrideNotes.Add($"帖时长覆盖为永久");
            }
            else if (customThreadDurationMinutes is { } customDur)
            {
                threadDurationMinutes = Math.Clamp(customDur, 1, MaxThreadDurationMinutes);
                overrideNotes.Add($"帖时长覆盖为 {FormatMinutes(threadDurationMinutes.Value)}");
            }
            else
            {
                threadDurationMinutes = spec.OpThreadDurationMinutes;
            }
        }
        else
        {
            threadAction = ThreadEnforcementAction.None;
            threadDurationMinutes = null;
        }

        return new ResolvedPunishmentPlan
        {
            Tier = spec.Tier,
            ApplyOpThreadPenalty = effectiveOpThread,
            IsReminderOnly = isReminderOnly,
            TimeoutMinutes = timeoutMinutes,
            ThreadAction = threadAction,
            ThreadDurationMinutes = threadDurationMinutes,
            ShouldPublicize = spec.ShouldPublicize || (!isReminderOnly && timeoutMinutes is > 0),
            RequiresManualPermissionReview = spec.RequiresManualPermissionReview,
            NextEscalationHint = spec.NextEscalationHint,
            CustomOverrideNote = overrideNotes.Count == 0 ? null : string.Join("；", overrideNotes),
        };
    }

    /// <summary>
    /// 解析 Modal 中的自定义帖子处理表达式：
    /// 留空=按默认；<c>无</c>/<c>不处理</c>/<c>none</c>；<c>优先归档 7d</c> / <c>优先归档 永久</c>；<c>锁帖 72h</c> / <c>锁帖 永久</c>。
    /// </summary>
    public static bool TryParseCustomThreadOverride(
        string? raw,
        out ThreadEnforcementAction? action,
        out int? durationMinutes,
        out bool permanent,
        out string error)
    {
        action = null;
        durationMinutes = null;
        permanent = false;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var parts = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var head = parts[0].ToLowerInvariant();

        if (head is "无" or "不处理" or "none" or "skip")
        {
            action = ThreadEnforcementAction.None;
            return true;
        }

        if (head is "优先归档" or "归档" or "priority" or "archive")
        {
            action = ThreadEnforcementAction.PriorityArchive;
        }
        else if (head is "锁帖" or "锁定" or "lock")
        {
            action = ThreadEnforcementAction.ThreadLock;
        }
        else
        {
            error = "帖子处理格式无效，示例：不处理、优先归档 7d、优先归档 永久、锁帖 72h";
            return false;
        }

        if (parts.Length == 1)
        {
            return true;
        }

        if (parts.Length > 2)
        {
            error = "帖子处理格式无效，动作与时长之间最多一个空格";
            return false;
        }

        var durToken = parts[1].ToLowerInvariant();
        if (durToken is "永久" or "forever" or "perm" or "permanent")
        {
            permanent = true;
            return true;
        }

        if (!TryParseDurationMinutes(durToken, MaxThreadDurationMinutes, out var mins, out error))
        {
            return false;
        }

        durationMinutes = mins;
        return true;
    }

    /// <summary>解析自定义禁言时长输入（留空=默认，<c>0</c>/<c>无</c>=不禁言，或 <c>30m/12h/7d</c>）。</summary>
    public static bool TryParseCustomTimeoutOverride(
        string? raw,
        out int? timeoutMinutes,
        out bool disableTimeout,
        out string error)
    {
        timeoutMinutes = null;
        disableTimeout = false;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var value = raw.Trim().ToLowerInvariant();
        if (value is "0" or "无" or "none" or "不禁言")
        {
            disableTimeout = true;
            return true;
        }

        if (!TryParseDurationMinutes(value, MaxDiscordTimeoutMinutes, out var mins, out error))
        {
            return false;
        }

        timeoutMinutes = mins;
        return true;
    }

    /// <summary>解析 <c>m/h/d/w</c> 组合时长为分钟数。</summary>
    public static bool TryParseDurationMinutes(
        string raw,
        int maxMinutes,
        out int minutes,
        out string error)
    {
        minutes = 0;
        error = string.Empty;

        var value = raw.Trim();
        var matches = DurationSegmentRegex.Matches(value);
        if (matches.Count == 0)
        {
            error = "时长格式无效，示例：30m、12h、7d、1d12h";
            return false;
        }

        var consumed = string.Concat(matches.Select(m => m.Value));
        if (!string.Equals(consumed, value, StringComparison.OrdinalIgnoreCase))
        {
            error = "时长格式无效，示例：30m、12h、7d、1d12h";
            return false;
        }

        long totalMinutes = 0;
        foreach (Match match in matches)
        {
            if (!int.TryParse(match.Groups["value"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
                || amount <= 0)
            {
                error = "时长的每一段都必须是正整数";
                return false;
            }

            var unitMinutes = match.Groups["unit"].Value.ToLowerInvariant() switch
            {
                "m" => 1L,
                "h" => 60L,
                "d" => 1440L,
                "w" => 10080L,
                _ => 0L,
            };

            if (unitMinutes == 0 || amount > (maxMinutes - totalMinutes) / unitMinutes)
            {
                error = $"时长超出允许上限（最多 {FormatMinutes(maxMinutes)}）";
                return false;
            }

            totalMinutes += amount * unitMinutes;
        }

        if (totalMinutes < 1)
        {
            error = "时长至少为 1 分钟";
            return false;
        }

        minutes = (int)totalMinutes;
        return true;
    }

    /// <summary>解析逗号/空格/换行分隔的多个帖子目标（snowflake ID、&lt;#id&gt; 或 Discord 链接）。</summary>
    public static bool TryParseThreadTargets(
        string? raw,
        ulong expectedGuildId,
        out List<ulong> threadIds,
        out string error)
    {
        threadIds = [];
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var tokens = raw.Split([' ', '\t', '\r', '\n', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries);
        var seen = new HashSet<ulong>();

        foreach (var token in tokens)
        {
            var value = token.Trim();
            ulong parsedId;

            var mentionMatch = MentionRegex.Match(value);
            if (mentionMatch.Success)
            {
                if (!ulong.TryParse(mentionMatch.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out parsedId)
                    || parsedId == 0)
                {
                    error = $"无效的频道提及: {value}";
                    return false;
                }
            }
            else
            {
                var urlMatch = UrlRegex.Match(value);
                if (urlMatch.Success)
                {
                    if (!ulong.TryParse(urlMatch.Groups["guild"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var urlGuildId)
                        || urlGuildId != expectedGuildId)
                    {
                        error = $"链接不属于当前服务器: {value}";
                        return false;
                    }

                    if (!ulong.TryParse(urlMatch.Groups["thread"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out parsedId)
                        || parsedId == 0)
                    {
                        error = $"链接中的帖子 ID 无效: {value}";
                        return false;
                    }
                }
                else if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsedId)
                         || parsedId == 0)
                {
                    error = $"无法识别的帖子标识: {value}";
                    return false;
                }
            }

            if (seen.Add(parsedId))
            {
                threadIds.Add(parsedId);
            }
        }

        return true;
    }

    public static string FormatThreadAction(ThreadEnforcementAction action) => action switch
    {
        ThreadEnforcementAction.PriorityArchive => "优先归档",
        ThreadEnforcementAction.ThreadLock => "归档并锁帖",
        _ => "不处理",
    };

    public static string FormatDurationOrPermanent(int? minutes) =>
        minutes is { } value ? FormatMinutes(value) : "永久";

    public static string FormatMinutes(int minutes)
    {
        if (minutes % 1440 == 0)
        {
            return $"{minutes / 1440} 天";
        }

        if (minutes % 60 == 0)
        {
            return $"{minutes / 60} 小时";
        }

        var hours = minutes / 60;
        var rem = minutes % 60;
        return hours > 0 ? $"{hours} 小时 {rem} 分钟" : $"{rem} 分钟";
    }
}
