using System.Text;
using System.Text.RegularExpressions;
using Discord;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;

namespace Lunarium.Bot.Moderation.Component;

/// <summary>
/// 风控全套 Discord Components V2 卡片构建器：
/// 审批卡片（含状态流转与操作日志）、AI 放行灰卡（含捞回按钮）、日志状态卡、
/// 完整证据详情卡、第 1 档 DM 提醒卡、对外严格脱敏处罚公示卡及 /风控 查询卡。
/// </summary>
public static class ModerationCardBuilder
{
    public const string Scope = "mod";
    public const string ActionApprove = "approve";
    public const string ActionCustom = "custom";
    public const string ActionDismiss = "dismiss";
    public const string ActionEvidence = "evidence";
    public const string ActionCouncil = "council";
    public const string ActionReopen = "reopen";
    public const string ActionRetry = "retry";
    public const string ActionResolve = "resolve";
    public const string ActionCustomSubmit = "custom_submit";

    private static readonly Regex DiscordCustomEmojiRegex = new(
        @"<a?:([A-Za-z0-9_]+):\d+>",
        RegexOptions.Compiled);

    /// <summary>管理审批频道卡片（按单据状态原地流转）。</summary>
    public static MessageComponent BuildReviewCard(
        ModerationCase modCase,
        UserViolationStatus? currentUserStatus,
        ScriptPenaltyStatus? scriptStatus = null,
        int reviewTimeoutMinutes = 0)
    {
        var activeCount = currentUserStatus?.ActiveStreakCount ?? 0;
        var effectiveUserStatus = currentUserStatus ?? new UserViolationStatus
        {
            ActiveStreakCount = 0,
            RecommendedTier = 1,
            ActiveRecords = [],
            RecentRecords = [],
        };
        var recommendedTier = PunishmentTierTable.ResolveRecommendedTier(modCase, effectiveUserStatus, scriptStatus);

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(ResolveColor(modCase.Status));
            container.WithTextDisplay($"## 🛡️ 论坛风控审计 | {modCase}");
            container.WithSeparator();
            container.WithTextDisplay(BuildHeaderBlock(modCase, activeCount, recommendedTier, currentUserStatus, scriptStatus));
            container.WithSeparator();
            container.WithTextDisplay(BuildEvidencePreviewBlock(modCase));

            if (modCase.Triage is not null)
            {
                container.WithSeparator();
                container.WithTextDisplay(BuildTriageBlock(
                    modCase.Triage,
                    modCase.IsScriptCase(),
                    modCase.TriggeredRules.Contains(ModerationRuleKind.ScriptPatternSuspected)));
            }

            if (modCase.Execution is not null)
            {
                container.WithSeparator();
                container.WithTextDisplay(BuildExecutionResultBlock(modCase.Execution));
            }

            if (modCase.OperationLogs.Count > 0)
            {
                container.WithSeparator();
                container.WithTextDisplay(BuildOperationLogBlock(modCase.OperationLogs));
            }

            var timeoutHint = modCase.Status == ModerationCaseStatus.PendingReview && reviewTimeoutMinutes > 0
                ? $" | 将于 <t:{modCase.GetPendingReviewStartTime().AddMinutes(reviewTimeoutMinutes).ToUnixTimeSeconds()}:R> 超时关闭"
                : string.Empty;
            container.WithSeparator();
            container.WithTextDisplay($"-# 服务器: {modCase.GuildId} | 最后更新: <t:{modCase.LastUpdatedAt.ToUnixTimeSeconds()}:R>{timeoutHint}");

            AppendActionButtons(container, modCase, recommendedTier);
        }).Build();
    }

    /// <summary>AI 预审判定无需人工审批后发往审计日志频道的灰卡（支持人工捞回转审）。</summary>
    public static MessageComponent BuildAiDismissedLogCard(ModerationCase modCase, ulong? reopenedByActorId = null)
    {
        var isReopened = reopenedByActorId is not null || modCase.Status != ModerationCaseStatus.DismissedByAi;

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(isReopened ? Color.Blue : Color.LightGrey);
            container.WithTextDisplay($"## 🛡️ 风控审计记录 | {modCase}");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### {(isReopened ? "⬆️ 已人工捞回转审" : "⚪ AI 预审：无需人工审批（仅留档）")}
            > {(isReopened ? "AI 预审原判定无需人工审批，已转回人工审批" : "判定为正常互动/误报，未生成待审单")}
            - 用户: <@{modCase.TargetUserId}> ({Flatten(modCase.TargetDisplayName, 40)})
            - 身份: {(modCase.IsOpViolation ? "OP（帖子作者）" : "非 OP（回帖用户）")}
            - 触发规则: {FormatRules(modCase.TriggeredRules)}
            - 涉事帖子: {FormatThreadMentions(modCase.InvolvedThreadIds, 3)}
            """);

            if (modCase.Triage is { } triage)
            {
                container.WithSeparator();
                var summary = TriageTextSanitizer.NormalizeSummary(triage.Summary);
                container.WithTextDisplay($"""
                ### 🤖 判定依据 · 置信度 {triage.Confidence}
                {(summary.Length == 0 ? "（空）" : summary)}
                """);
            }

            if (reopenedByActorId is { } actor)
            {
                container.WithSeparator();
                container.WithTextDisplay($"- 已由 {FormatActor(actor)} 转入管理审批频道处理");
            }

            container.WithSeparator();
            container.WithTextDisplay($"-# 服务器: {modCase.GuildId} | 记录时间: <t:{modCase.LastUpdatedAt.ToUnixTimeSeconds()}:R>");

            container.WithActionRow(row =>
            {
                if (!isReopened)
                {
                    row.WithButton(
                        label: "⬆️ 人工捞回转审",
                        customId: CustomId.CreateIdString(Scope, ActionReopen, modCase.CaseId.ToString()),
                        style: ButtonStyle.Primary);
                }

                row.WithButton(
                    label: "🔍 完整证据",
                    customId: CustomId.CreateIdString(Scope, ActionEvidence, modCase.CaseId.ToString()),
                    style: ButtonStyle.Secondary);

                if (modCase.Triage?.Council is not null)
                {
                    row.WithButton(
                        label: "合议笔录",
                        customId: CustomId.CreateIdString(Scope, ActionCouncil, modCase.CaseId.ToString()),
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("⚖️"));
                }
            });
        }).Build();
    }

    /// <summary>AI 驳回（Dismiss）后发往管理审批频道的极简跳转短卡片（人工捞回后原地追加状态行）。</summary>
    public static MessageComponent BuildReviewDismissNoticeCard(ModerationCase modCase, ulong? reopenedByActorId = null)
    {
        var isReopened = reopenedByActorId is not null || modCase.Status != ModerationCaseStatus.DismissedByAi;
        var rulesLabel = FormatRules(modCase.TriggeredRules);
        var linkLine = modCase.AuditLogChannelId != 0 && modCase.AuditLogMessageId != 0
            ? $"https://discord.com/channels/{modCase.GuildId}/{modCase.AuditLogChannelId}/{modCase.AuditLogMessageId}"
            : $"{modCase} · <@{modCase.TargetUserId}>（未配置独立日志频道）";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(isReopened ? Color.Blue : Color.LightGrey);
            container.WithTextDisplay($"## [{rulesLabel}] - AI 已驳回触发: 判定为正常互动/误报");
            container.WithSeparator();
            container.WithTextDisplay(linkLine);

            if (isReopened)
            {
                container.WithSeparator();
                var actorText = reopenedByActorId is { } actor ? FormatActor(actor) : "管理员";
                container.WithTextDisplay($"⬆️ 已由 {actorText} 人工捞回转审");
            }
        }).Build();
    }

    /// <summary>独立日志频道中的风控状态追踪卡（随单据状态原地刷新）。</summary>
    public static MessageComponent BuildAuditStatusCard(ModerationCase modCase)
    {
        var lastLog = modCase.OperationLogs.LastOrDefault();

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(ResolveColor(modCase.Status));
            container.WithTextDisplay($"## 🛡️ 风控状态记录 | {modCase}");
            container.WithSeparator();
            container.WithTextDisplay($"""
            ### {FormatStatusLabel(modCase.Status)}
            - 用户: <@{modCase.TargetUserId}>
            - 规则: {FormatRules(modCase.TriggeredRules)}
            - 涉事帖子: {FormatThreadMentions(modCase.InvolvedThreadIds, 3)}
            - 来源: {(modCase.Source == ModerationCaseSource.ManualCommand ? "管理手动处罚" : "自动检测 + 审单")}
            {(modCase.Execution is { } exec ? $"- 生效档位: 第 {exec.AppliedTier} 档（账本 {(exec.LedgerRecordId is { } rid ? ViolationRecord.FormatId(rid) : "未记账")}）" : string.Empty)}
            {(modCase.Execution is { AutoExecuted: true } autoExec ? $"- 执行方式: ⚡ 系统自动提醒第 {autoExec.AppliedTier} 档（{FormatAutoExecuteCriteria(modCase.Triage)}）" : string.Empty)}
            {(lastLog is not null ? $"- 最新操作: {FormatActor(lastLog.ActorId)} · {lastLog.Action}（{Flatten(lastLog.Detail, 120)}）" : string.Empty)}
            """);
            container.WithSeparator();
            container.WithTextDisplay($"-# 服务器: {modCase.GuildId} | 更新于 <t:{modCase.LastUpdatedAt.ToUnixTimeSeconds()}:R>");
            container.WithActionRow(row =>
            {
                row.WithButton(
                    label: "🔍 完整证据",
                    customId: CustomId.CreateIdString(Scope, ActionEvidence, modCase.CaseId.ToString()),
                    style: ButtonStyle.Secondary);

                if (modCase.Triage?.Council is not null)
                {
                    row.WithButton(
                        label: "合议笔录",
                        customId: CustomId.CreateIdString(Scope, ActionCouncil, modCase.CaseId.ToString()),
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("⚖️"));
                }
            });
        }).Build();
    }

    /// <summary>ephemeral 完整证据详情卡（供管理员核查原文快照、删除存活秒数与 AI 工具轨迹）。</summary>
    public static MessageComponent BuildEvidenceDetailCard(ModerationCase modCase)
    {
        const int maxChars = 3400;
        var sb = new StringBuilder();

        sb.AppendLine($"**涉事帖子（{modCase.InvolvedThreadIds.Count}）**：{FormatThreadIdList(modCase.InvolvedThreadIds, 30)}");
        sb.AppendLine();

        var shown = 0;
        foreach (var ev in modCase.EvidenceSnapshots)
        {
            if (shown >= 15)
            {
                break;
            }

            var text = BuildEvidenceSnippet(ev, 140);
            var delInfo = FormatDeleteInfo(ev);
            var jumpUrl = $"https://discord.com/channels/{modCase.GuildId}/{ev.ThreadId}/{ev.MessageId}";
            var line = $"- <t:{ev.CreatedAt.ToUnixTimeSeconds()}:T> [原帖]({jumpUrl}){delInfo}\n  > {text}\n";

            if (sb.Length + line.Length > maxChars - 900)
            {
                break;
            }

            sb.Append(line);
            shown++;
        }

        if (modCase.EvidenceSnapshots.Count > shown)
        {
            sb.AppendLine($"-# 其余 {modCase.EvidenceSnapshots.Count - shown} 条证据已省略");
        }

        if (modCase.Triage is { } triage)
        {
            sb.AppendLine();
            sb.AppendLine($"**AI 调查轨迹**：{Flatten(triage.ToolTraceSummary ?? "无", 240)}");
            if (!string.IsNullOrWhiteSpace(triage.TokenSummary))
            {
                sb.AppendLine($"-# Token: {triage.TokenSummary} | 轮次: {triage.TurnsUsed}");
            }
        }

        if (modCase.OperationLogs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"**操作记录（共 {modCase.OperationLogs.Count} 条）**：");
            var groups = GroupOperationLogs(modCase.OperationLogs);
            var shownGroups = 0;
            foreach (var group in groups)
            {
                var line = FormatOperationLogLine(group, 140);
                if (sb.Length + line.Length > maxChars - 80)
                {
                    break;
                }

                sb.AppendLine(line);
                shownGroups++;
            }

            if (groups.Count > shownGroups)
            {
                sb.AppendLine($"-# 其余 {groups.Count - shownGroups} 组操作记录已省略");
            }
        }

        var body = sb.ToString();
        if (body.Length > maxChars)
        {
            body = TruncateSafe(body, maxChars);
        }

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(ResolveColor(modCase.Status));
            container.WithTextDisplay($"### 🔍 完整证据 | {modCase}");
            container.WithSeparator();
            container.WithTextDisplay(body);
        }).Build();
    }

    /// <summary>ephemeral MAGI 合议庭完整笔录卡片（R1 陈述、声明式补证、R2 交锋/改票、SOLOMON-0 少数派回应）。</summary>
    public static MessageComponent BuildCouncilTranscriptCard(ModerationCase modCase)
    {
        const int maxChars = 3500;
        var council = modCase.Triage?.Council;
        if (council is null)
        {
            return new ComponentBuilderV2().WithContainer(container =>
            {
                container.WithAccentColor(Color.LightGrey);
                container.WithTextDisplay($"### ⚖️ 合议笔录 | {modCase}");
                container.WithSeparator();
                container.WithTextDisplay("本单据不是通过 MAGI 合议庭模式生成的，无合议笔录。");
            }).Build();
        }

        var sb = new StringBuilder();
        var phaseLabel = council.Debated ? "经 1 轮交锋" : "快路径一致跳过交锋";
        var changedText = council.ChangedMinds.Count > 0 ? $" | 改票: {string.Join("、", council.ChangedMinds)}" : string.Empty;
        sb.AppendLine($"**票型**：{council.FinalEscalateCount} Escalate : {council.FinalDismissCount} Dismiss（{phaseLabel}{changedText}）");

        sb.AppendLine();
        sb.AppendLine("**第一轮独立盲审（R1）**");
        foreach (var member in council.Members)
        {
            var flags = new List<string>(2);
            if (member.ScriptSuspected)
            {
                flags.Add("脚本");
            }
            else if (member.AntiEvasionSuspected)
            {
                flags.Add("反规避");
            }

            var flagText = flags.Count > 0 ? $" | {string.Join('/', flags)}" : string.Empty;
            sb.AppendLine($"- **{member.Role}** (`{member.Vote}/{member.Confidence}`{flagText})：{Flatten(member.Statement, 220)}");
            if (!string.IsNullOrWhiteSpace(member.Challenge))
            {
                sb.AppendLine($"  -# 质询：{Flatten(member.Challenge, 130)}");
            }
        }

        if (council.Supplements.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"**补充查证（R1 声明式发起，共 {council.Supplements.Count} 项）**");
            foreach (var supp in council.Supplements)
            {
                var target = string.IsNullOrWhiteSpace(supp.AroundMessageId)
                    ? $"{supp.Tool}({supp.TargetId})"
                    : $"{supp.Tool}({supp.TargetId}, mid={supp.AroundMessageId})";
                sb.AppendLine($"- `{supp.RequestedBy}` → `{target}` [{supp.RowCount}行]：{Flatten(supp.Reason, 80)}");
            }
        }

        if (council.Debated)
        {
            sb.AppendLine();
            sb.AppendLine("**第二轮交叉交锋（R2）**");
            foreach (var member in council.Members)
            {
                var changedBadge = member.ChangedMind ? " 【改票】" : string.Empty;
                sb.AppendLine($"- **{member.Role}** (`{member.EffectiveVote}/{member.EffectiveConfidence}`{changedBadge})：{Flatten(member.Rebuttal ?? string.Empty, 180)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(council.MinorityResponse))
        {
            sb.AppendLine();
            sb.AppendLine($"**SOLOMON-0 少数派 / 共识回应**：{Flatten(council.MinorityResponse, 320)}");
        }

        var body = sb.ToString();
        if (body.Length > maxChars)
        {
            body = TruncateSafe(body, maxChars - 20) + "\n-# 笔录已截断";
        }

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(ResolveColor(modCase.Status));
            container.WithTextDisplay($"### ⚖️ MAGI 合议笔录 | {modCase}");
            container.WithSeparator();
            container.WithTextDisplay(body);
            container.WithSeparator();
            container.WithTextDisplay($"-# 调用 {council.CallsCount} 次 | 缓存命中 {council.CacheHitPercent:0.0}% | 耗时 {council.WallMilliseconds / 1000.0:0.0}s");
        }).Build();
    }

    /// <summary>发往用户的温和提醒 DM 卡（第 1~3 档，以系统名义发送，不暴露任何管理员信息）。</summary>
    public static MessageComponent BuildDmReminderCard(DmReminderPayload payload)
    {
        var (accentColor, heading, introLine, actionLine, resetLine) = payload.AppliedTier switch
        {
            <= 1 => (
                new Color(0x58B9FF),
                "### 💬 论坛互动节奏小提示",
                "你好呀，系统留意到你近期在论坛中的互动频率偏高，这里善意提醒一下，希望能让社区里更多作品和讨论都有被看到的机会：",
                $"仅作温和提醒，**不影响正常发言**（当前第 {payload.AppliedTier} / {PunishmentTierTable.ReminderOnlyMaxTier} 次提醒）",
                $"只要从现在起连续 {payload.CleanResetDays} 天保持正常互动节奏，本次提醒记录就会自动清零。"),
            2 => (
                Color.Teal,
                "### 💬 论坛互动节奏提醒",
                "你好呀，系统再次留意到你近期的论坛互动频率偏高，麻烦稍微放慢一下发帖或顶帖的间隔哦：",
                $"仍为温和提醒，**不影响正常发言**（当前第 {payload.AppliedTier} / {PunishmentTierTable.ReminderOnlyMaxTier} 次提醒）",
                $"只要从现在起连续 {payload.CleanResetDays} 天保持正常互动节奏，此前的提醒记录都会自动清零。"),
            _ => (
                Color.Gold,
                $"### 📌 论坛互动节奏提醒（第 {payload.AppliedTier} 次）",
                "你好呀，系统近期已经多次检测到你的论坛互动频率偏高。本次仍是最后一次温和提醒，不会限制发言，但之后就需要特别留意一下频率啦：",
                $"最后一次温和提醒，**本次仍不影响正常发言**（当前第 {payload.AppliedTier} / {PunishmentTierTable.ReminderOnlyMaxTier} 次提醒）",
                $"只要从现在起连续 {payload.CleanResetDays} 天保持正常互动节奏，累计提醒记录就会自动清零。"),
        };

        var sb = new StringBuilder();
        sb.AppendLine(introLine);
        sb.AppendLine();
        sb.AppendLine($"- **触发情形**：{payload.PrimaryRule.DescribeForUserTitle()}（{Flatten(payload.Reason, 240)}）");
        sb.AppendLine($"- **本次处理**：{actionLine}");

        if (!string.IsNullOrWhiteSpace(payload.ThreadPenaltySummary))
        {
            sb.AppendLine($"- **涉事帖子处理**：{payload.ThreadPenaltySummary}");
        }

        sb.AppendLine($"- **后续说明**：{payload.NextEscalationHint}");
        sb.AppendLine($"- **记录清零**：{resetLine}");

        var hasAppealChannel = payload.AppealChannelId != 0;
        var footerText = hasAppealChannel
            ? $"-# 本消息由社区风控系统自动发送。如果是正常交流被系统误判，或想了解具体节奏建议，随时可以点下方按钮前往 <#{payload.AppealChannelId}> 联系管理，我们会尽快核实。"
            : "-# 本消息由社区风控系统自动发送。如果是正常交流被系统误判，或对规则有疑问，欢迎随时通过社区工单联系管理核实。";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(accentColor);
            container.WithTextDisplay(heading);
            container.WithSeparator();
            container.WithTextDisplay(sb.ToString());
            container.WithSeparator();
            container.WithTextDisplay(footerText);

            if (hasAppealChannel && payload.GuildId != 0)
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "联系管理",
                        style: ButtonStyle.Link,
                        emote: new Emoji("📝"),
                        url: $"https://discord.com/channels/{payload.GuildId}/{payload.AppealChannelId}");
                });
            }
        }).Build();
    }

    /// <summary>
    /// 对外处罚公示卡片（严格信息保护）：
    /// 严禁包含任何管理员/操作人、内部单号、AI 调查过程及具体涉事帖子链接。
    /// </summary>
    public static MessageComponent BuildPublicityCard(PublicityPayload payload)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"- 处理对象: <@{payload.UserId}>");
        sb.AppendLine($"- 违规类型: {payload.PrimaryRule.DescribeForPublicity()}");

        var penalties = new List<string>(2);
        if (payload.TimeoutMinutes is { } timeoutMins)
        {
            penalties.Add($"禁言 {PunishmentTierTable.FormatMinutes(timeoutMins)}");
        }

        if (payload.ThreadAction != ThreadEnforcementAction.None && payload.AffectedThreadCount > 0)
        {
            penalties.Add(
                $"涉事帖子（{payload.AffectedThreadCount} 个）已{PunishmentTierTable.FormatThreadAction(payload.ThreadAction)} {PunishmentTierTable.FormatDurationOrPermanent(payload.ThreadDurationMinutes)}");
        }

        sb.AppendLine($"- 处罚措施: {(penalties.Count == 0 ? "违规记录" : string.Join("；", penalties))}");
        sb.AppendLine($"- 累计情况: 当前周期内第 {payload.ActiveStreakCount} 次违规（{payload.NextEscalationHint}）");

        var hasAppealChannel = payload.AppealChannelId != 0;
        var footerText = hasAppealChannel
            ? $"-# 连续 {payload.CleanResetDays} 天无新违规后违规次数自动清零；如果对该结果有异议，请前往 <#{payload.AppealChannelId}> 联系管理。"
            : $"-# 连续 {payload.CleanResetDays} 天无新违规后违规次数自动清零。";

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(Color.Orange);
            container.WithTextDisplay("### 📢 论坛秩序处罚公示");
            container.WithSeparator();
            container.WithTextDisplay(sb.ToString());
            container.WithSeparator();
            container.WithTextDisplay(footerText);

            if (hasAppealChannel && payload.GuildId != 0)
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "联系管理",
                        style: ButtonStyle.Link,
                        emote: new Emoji("📝"),
                        url: $"https://discord.com/channels/{payload.GuildId}/{payload.AppealChannelId}");
                });
            }
        }).Build();
    }

    /// <summary><c>/风控 查询</c> 展示卡片。</summary>
    public static MessageComponent BuildUserQueryCard(
        string guildName,
        ulong userId,
        UserViolationStatus status,
        int cleanResetDays,
        ScriptPenaltyStatus? scriptStatus = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"- 目标用户: <@{userId}>");
        sb.AppendLine($"- 当前有效违规次数: **{status.ActiveStreakCount} 次**（常规推荐按 **第 {status.RecommendedTier} 档** 处理）");

        if (status.LastEffectiveTier is { } lastTier && lastTier > status.ActiveStreakCount)
        {
            sb.AppendLine($"- 跳级记录: 最近一次生效处罚曾跳级至 **第 {lastTier} 档**");
        }

        sb.AppendLine(status.ResetsAt is { } resetsAt
            ? $"- 预计自动清零: <t:{resetsAt.ToUnixTimeSeconds()}:F>（<t:{resetsAt.ToUnixTimeSeconds()}:R>，连续 {cleanResetDays} 天无新违规）"
            : "- 预计自动清零: 当前无活跃违规计数");

        if (status.LastManualReset is { } manualReset)
        {
            sb.AppendLine($"- 最近手工清零: <t:{manualReset.ResetAt.ToUnixTimeSeconds()}:R> by {FormatActor(manualReset.ActorId)}（{Flatten(manualReset.Reason, 80)}）");
        }

        if (scriptStatus is { RecentRecords.Count: > 0 })
        {
            var nextScriptTier = PunishmentTierTable.ResolveScriptRecommendedTier(status, scriptStatus);
            sb.AppendLine();
            sb.AppendLine($"**脚本处罚档案（永久记录，有效 {scriptStatus.ActiveRecordCount} 条，最高第 {scriptStatus.MaxEffectiveTier} 档，再犯脚本建议第 {nextScriptTier} 档）**：");
            foreach (var sr in scriptStatus.RecentRecords.Take(6))
            {
                var revokedTag = sr.IsRevoked ? " ~~[已撤销]~~" : string.Empty;
                var caseTag = sr.CaseId is { } scid ? $" ({ModerationCase.FormatId(scid)})" : string.Empty;
                var ledgerTag = sr.LedgerRecordId is { } lid ? $" / `{ViolationRecord.FormatId(lid)}`" : string.Empty;
                sb.AppendLine(
                    $"- `{ScriptPenaltyRecord.FormatId(sr.RecordId)}`{caseTag}{ledgerTag} <t:{sr.ExecutedAt.ToUnixTimeSeconds()}:d> | 第{sr.AppliedTier}档 | {Flatten(sr.Reason, 50)}{revokedTag}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("**近期记录（最多 10 条）**：");

        if (status.RecentRecords.Count == 0)
        {
            sb.AppendLine("暂无违规记录");
        }
        else
        {
            foreach (var r in status.RecentRecords)
            {
                var revokedTag = r.IsRevoked ? " ~~[已撤销]~~" : string.Empty;
                var caseTag = r.CaseId is { } cid ? $" ({ModerationCase.FormatId(cid)})" : string.Empty;
                var timeoutTag = r.TimeoutMinutes is { } m
                    ? $"禁言{PunishmentTierTable.FormatMinutes(m)}"
                    : (r.EffectiveTier <= PunishmentTierTable.ReminderOnlyMaxTier ? "仅提醒" : "未禁言");
                var threadTag = string.IsNullOrWhiteSpace(r.ThreadActionsSummary) ? string.Empty : $" + {r.ThreadActionsSummary}";
                sb.AppendLine(
                    $"- `{ViolationRecord.FormatId(r.RecordId)}`{caseTag} <t:{r.ExecutedAt.ToUnixTimeSeconds()}:d> | 第{r.EffectiveTier}档 ({timeoutTag}{threadTag}) | {Flatten(r.Reason, 60)}{revokedTag}");
            }
        }

        var body = sb.ToString();
        if (body.Length > 3600)
        {
            body = body[..3600];
        }

        return new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(Color.Blue);
            container.WithTextDisplay($"### 📋 风控档案 | {guildName}");
            container.WithSeparator();
            container.WithTextDisplay(body);
        }).Build();
    }

    private static string BuildHeaderBlock(
        ModerationCase modCase,
        int activeCount,
        int recommendedTier,
        UserViolationStatus? status,
        ScriptPenaltyStatus? scriptStatus)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### {FormatStatusLabel(modCase.Status)}");
        sb.AppendLine($"- 嫌疑用户: <@{modCase.TargetUserId}> ({Flatten(modCase.TargetDisplayName, 40)})");
        sb.AppendLine($"- 身份类型: {(modCase.IsOpViolation ? "OP（帖子作者）" : "非 OP（回帖用户）")}");
        sb.AppendLine($"- 触发规则: {FormatRules(modCase.TriggeredRules)}");
        sb.AppendLine($"- 涉事帖子（{modCase.InvolvedThreadIds.Count}）: {FormatThreadMentions(modCase.InvolvedThreadIds, 3)}");

        if (modCase.IsScriptCase())
        {
            var scriptHint = scriptStatus is { ActiveRecordCount: > 0 }
                ? $"（永久脚本档案已有 {scriptStatus.ActiveRecordCount} 条，最高第 {scriptStatus.MaxEffectiveTier} 档）"
                : "（首次检出疑似脚本）";
            sb.AppendLine($"- 🚨 **疑似脚本顶帖（强制人工复核，永不自动执行；已套用脚本跳级建议：第 {recommendedTier} 档）** {scriptHint}");
        }

        if (modCase.Execution is { AutoExecuted: true } autoExec)
        {
            sb.AppendLine($"- 执行方式: ⚡ **系统自动提醒（第 {autoExec.AppliedTier} 档）**（{FormatAutoExecuteCriteria(modCase.Triage)}）");
            if (autoExec.LedgerRecordId is { } autoRecordId)
            {
                sb.AppendLine($"- 复核提示: 如判定有误，可使用 `/风控 撤销 {ViolationRecord.FormatId(autoRecordId)}` 回滚账本记录");
            }
        }

        if (modCase.Status == ModerationCaseStatus.PendingReview)
        {
            var spec = PunishmentTierTable.GetSpec(recommendedTier);
            var userAction = spec.TimeoutMinutes is { } mins ? $"禁言 {PunishmentTierTable.FormatMinutes(mins)}" : "DM 提醒 + 记账";
            var opExtra = modCase.IsOpViolation && spec.OpThreadAction != ThreadEnforcementAction.None
                ? $" + 涉事帖 {PunishmentTierTable.FormatThreadAction(spec.OpThreadAction)} {PunishmentTierTable.FormatDurationOrPermanent(spec.OpThreadDurationMinutes)}"
                : string.Empty;

            var tierLabel = modCase.IsScriptCase() ? $"脚本跳级 **第 {recommendedTier} 档**" : $"**第 {recommendedTier} 档**";
            sb.AppendLine($"- 历史有效违规: **{activeCount} 次** → 建议 {tierLabel}（{userAction}{opExtra}）");
            if (status?.LastEffectiveTier is { } lastTier && lastTier > activeCount)
            {
                sb.AppendLine($"- ⚠️ 该用户本周期曾被跳级处罚至第 {lastTier} 档");
            }
        }

        return sb.ToString();
    }

    private static string BuildEvidencePreviewBlock(ModerationCase modCase)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### 📝 证据摘要（共 {modCase.EvidenceSnapshots.Count} 条）");
        sb.AppendLine($"- 触发概述: {Flatten(modCase.TriggerSummary, 220)}");

        foreach (var ev in modCase.EvidenceSnapshots.Take(3))
        {
            var snippet = BuildEvidenceSnippet(ev, 70);
            var del = FormatDeleteInfo(ev);
            var jumpUrl = $"https://discord.com/channels/{modCase.GuildId}/{ev.ThreadId}/{ev.MessageId}";
            sb.AppendLine($"> <t:{ev.CreatedAt.ToUnixTimeSeconds()}:T> · [原帖]({jumpUrl}){del} · {snippet}");
        }

        if (modCase.EvidenceSnapshots.Count > 3)
        {
            sb.AppendLine($"-# 还有 {modCase.EvidenceSnapshots.Count - 3} 条证据，请点「🔍 完整证据」查看");
        }

        return sb.ToString();
    }

    private static string BuildTriageBlock(TriageSnapshot triage, bool isScriptCase, bool hasScriptRuleTrigger)
    {
        if (triage.AiFallback)
        {
            return $"""
            ### 🤖 AI 预审：⚠️ 已降级转人工
            > {Flatten(triage.FallbackReason ?? "AI 预审不可用", 220)}
            """;
        }

        var sb = new StringBuilder();
        var badge = triage.EscalatedDueToLowConfidence
            ? "⚠️ 低置信度强制转审"
            : triage.Decision == TriageDecision.Dismiss
                ? (isScriptCase
                    ? "⚠️ 疑似脚本强制转审"
                    : hasScriptRuleTrigger
                        ? "⚠️ 规则疑脚本强制复核（AI 未认定脚本）"
                        : $"原 AI 判定放行 · 置信度 {triage.Confidence}")
                : $"置信度 {triage.Confidence}";
        var summary = TriageTextSanitizer.NormalizeSummary(triage.Summary);

        if (triage.Council is { } council)
        {
            var phase = council.Debated
                ? (council.ChangedMinds.Count > 0 ? $"经交锋·改票:{string.Join('/', council.ChangedMinds)}" : "经交锋")
                : "快路径";
            sb.AppendLine($"### ⚖️ MAGI 合议 · {council.FinalEscalateCount}:{council.FinalDismissCount}（{phase}）· {badge}");
            foreach (var member in council.Members)
            {
                var voteLabel = member.EffectiveVote == TriageDecision.Escalate ? "Escalate" : "Dismiss";
                sb.AppendLine($"- **{member.Role}** (`{voteLabel}`)：{Flatten(member.EffectiveOneLiner, 80)}");
            }

            sb.AppendLine($"**SOLOMON-0 终审**：{(summary.Length == 0 ? "（空）" : summary)}");
        }
        else
        {
            sb.AppendLine($"### 🤖 AI 结论 · {badge}");
            sb.AppendLine(summary.Length == 0 ? "（空）" : summary);
        }

        if (triage.ScriptSuspected)
        {
            sb.AppendLine($"- 🚨 **疑似脚本**：{Flatten(triage.AntiEvasionNote ?? "建议按脚本跳级阶梯核查处罚", 180)}");
        }
        else if (triage.AntiEvasionSuspected)
        {
            sb.AppendLine($"- 🚨 **疑似反规避**：{Flatten(triage.AntiEvasionNote ?? "建议管理员核查是否跳级处罚", 180)}");
        }

        return sb.ToString();
    }

    private static string BuildExecutionResultBlock(CaseExecutionState exec)
    {
        var sb = new StringBuilder();
        sb.AppendLine(exec.AutoExecuted
            ? $"### ⚡ 自动提醒详情（第 {exec.AppliedTier} 档）"
            : $"### ⚖️ 执行详情（第 {exec.AppliedTier} 档）");
        sb.AppendLine($"- 原因: {Flatten(exec.EffectiveReason, 200)}");

        if (!string.IsNullOrWhiteSpace(exec.CustomOverrideNote))
        {
            sb.AppendLine($"- 自定义覆盖: {exec.CustomOverrideNote}");
        }

        sb.AppendLine($"- 用户侧: {FormatStepBadge(exec.UserStep.Status)} {exec.UserStep.Detail ?? "待执行"}");

        if (exec.UserStep.DmFailed)
        {
            sb.AppendLine("- ⚠️ **DM 提醒发送失败**（未发送公开回退提醒，仅记账留痕）");
        }

        if (exec.AppliedTier >= PunishmentTierTable.MaxTier)
        {
            sb.AppendLine($"- 🚨 **第 {PunishmentTierTable.MaxTier} 档人工复核提醒**：请管理组评估是否取消发帖权限、累加时长或封禁");
        }

        if (exec.ThreadSteps.Count > 0)
        {
            sb.AppendLine($"- 涉事帖 Archive RPC（{exec.ThreadSteps.Count} 帖）：");
            foreach (var step in exec.ThreadSteps.Take(8))
            {
                sb.AppendLine($"  - <#{step.ThreadId}> {FormatStepBadge(step.Status)} {Flatten(step.Detail ?? "待执行", 120)}");
            }

            if (exec.ThreadSteps.Count > 8)
            {
                sb.AppendLine($"  - -# 其余 {exec.ThreadSteps.Count - 8} 帖请点「完整证据」查看");
            }
        }

        sb.AppendLine($"- 违规账本: {(exec.LedgerRecordId is { } rid ? $"`{ViolationRecord.FormatId(rid)}`" : "未写入")}");

        if (exec.ScriptPenaltyRecordId is { } spId)
        {
            sb.AppendLine($"- 脚本处罚档案: `{ScriptPenaltyRecord.FormatId(spId)}`（永久留存）");
        }

        if (exec.PublicitySent)
        {
            sb.AppendLine("- 处罚公示: ✅ 已发送脱敏公示");
        }
        else if (!string.IsNullOrWhiteSpace(exec.PublicityError))
        {
            sb.AppendLine($"- 处罚公示: ❌ {Flatten(exec.PublicityError, 120)}");
        }

        return sb.ToString();
    }

    private static string BuildOperationLogBlock(IReadOnlyList<CaseOperationLog> logs)
    {
        var groups = GroupOperationLogs(logs);
        var shown = groups.TakeLast(4).ToList();
        var sb = new StringBuilder();
        sb.AppendLine("### 📜 最近操作");
        foreach (var group in shown)
        {
            sb.AppendLine(FormatOperationLogLine(group, 100));
        }

        if (groups.Count > shown.Count)
        {
            sb.AppendLine($"-# 其余 {groups.Count - shown.Count} 组较早操作请点「🔍 完整证据」查看");
        }

        return sb.ToString();
    }

    private static void AppendActionButtons(
        ContainerBuilder container,
        ModerationCase modCase,
        int recommendedTier)
    {
        var idText = modCase.CaseId.ToString();
        var hasCouncil = modCase.Triage?.Council is not null;

        switch (modCase.Status)
        {
            case ModerationCaseStatus.PendingReview:
                container.WithActionRow(row =>
                {
                    var approveLabel = modCase.IsScriptCase()
                        ? $"按建议执行（脚本第 {recommendedTier} 档）"
                        : $"按建议执行（第 {recommendedTier} 档）";
                    row.WithButton(
                        label: approveLabel,
                        customId: CustomId.CreateIdString(Scope, ActionApprove, idText),
                        style: ButtonStyle.Success,
                        emote: new Emoji("✅"));
                    row.WithButton(
                        label: "自定义 / 跳级",
                        customId: CustomId.CreateIdString(Scope, ActionCustom, idText),
                        style: ButtonStyle.Primary,
                        emote: new Emoji("⚙️"));
                    row.WithButton(
                        label: "误报忽略",
                        customId: CustomId.CreateIdString(Scope, ActionDismiss, idText),
                        style: ButtonStyle.Danger,
                        emote: new Emoji("❌"));
                    row.WithButton(
                        label: "完整证据",
                        customId: CustomId.CreateIdString(Scope, ActionEvidence, idText),
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("🔍"));
                    if (hasCouncil)
                    {
                        row.WithButton(
                            label: "合议笔录",
                            customId: CustomId.CreateIdString(Scope, ActionCouncil, idText),
                            style: ButtonStyle.Secondary,
                            emote: new Emoji("⚖️"));
                    }
                });
                break;

            case ModerationCaseStatus.PartialFailed:
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "重试失败步骤",
                        customId: CustomId.CreateIdString(Scope, ActionRetry, idText),
                        style: ButtonStyle.Primary,
                        emote: new Emoji("🔄"));
                    row.WithButton(
                        label: "标记人工接管结案",
                        customId: CustomId.CreateIdString(Scope, ActionResolve, idText),
                        style: ButtonStyle.Success,
                        emote: new Emoji("✅"));
                    row.WithButton(
                        label: "完整证据",
                        customId: CustomId.CreateIdString(Scope, ActionEvidence, idText),
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("🔍"));
                    if (hasCouncil)
                    {
                        row.WithButton(
                            label: "合议笔录",
                            customId: CustomId.CreateIdString(Scope, ActionCouncil, idText),
                            style: ButtonStyle.Secondary,
                            emote: new Emoji("⚖️"));
                    }
                });
                break;

            case ModerationCaseStatus.Executed:
            case ModerationCaseStatus.DismissedByStaff:
            case ModerationCaseStatus.Revoked:
            case ModerationCaseStatus.Expired:
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "完整证据",
                        customId: CustomId.CreateIdString(Scope, ActionEvidence, idText),
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("🔍"));
                    if (hasCouncil)
                    {
                        row.WithButton(
                            label: "合议笔录",
                            customId: CustomId.CreateIdString(Scope, ActionCouncil, idText),
                            style: ButtonStyle.Secondary,
                            emote: new Emoji("⚖️"));
                    }
                });
                break;
        }
    }

    private static Color ResolveColor(ModerationCaseStatus status) => status switch
    {
        ModerationCaseStatus.PendingReview => Color.Blue,
        ModerationCaseStatus.Executing => Color.Teal,
        ModerationCaseStatus.Executed => Color.Green,
        ModerationCaseStatus.PartialFailed => Color.Orange,
        ModerationCaseStatus.DismissedByAi => Color.LightGrey,
        ModerationCaseStatus.DismissedByStaff => Color.DarkerGrey,
        ModerationCaseStatus.Revoked => Color.Gold,
        ModerationCaseStatus.Expired => Color.DarkGrey,
        _ => Color.Default,
    };

    private static string FormatStatusLabel(ModerationCaseStatus status) => status switch
    {
        ModerationCaseStatus.PendingReview => "🔵 待人工审批",
        ModerationCaseStatus.Executing => "⏳ 正在执行处罚",
        ModerationCaseStatus.Executed => "✅ 已执行结案",
        ModerationCaseStatus.PartialFailed => "🟠 部分步骤失败（待重试）",
        ModerationCaseStatus.DismissedByAi => "⚪ 无需人工审批（AI 已留档）",
        ModerationCaseStatus.DismissedByStaff => "⛔ 已判定误报忽略",
        ModerationCaseStatus.Revoked => "↩️ 已撤销回滚",
        ModerationCaseStatus.Expired => "⌛ 已超时自动关闭",
        _ => status.ToString(),
    };

    private static string FormatStepBadge(ExecutionStepStatus status) => status switch
    {
        ExecutionStepStatus.Succeeded => "✅",
        ExecutionStepStatus.SucceededWithWarning => "⚠️",
        ExecutionStepStatus.Failed => "❌",
        ExecutionStepStatus.Skipped => "⏭️",
        _ => "⏳",
    };

    private static string FormatRules(IReadOnlyList<ModerationRuleKind> rules) =>
        rules.Count == 0
            ? "未标注"
            : string.Join("、", rules.Distinct().Select(r => r.DescribeForStaff()));

    private static string FormatThreadMentions(IReadOnlyList<ulong> threadIds, int maxShow)
    {
        if (threadIds.Count == 0)
        {
            return "无";
        }

        var shown = threadIds.Take(maxShow).Select(id => $"<#{id}>");
        var text = string.Join(" ", shown);
        return threadIds.Count > maxShow ? $"{text} 等共 {threadIds.Count} 帖" : text;
    }

    private static string FormatThreadIdList(IReadOnlyList<ulong> threadIds, int maxShow)
    {
        if (threadIds.Count == 0)
        {
            return "无";
        }

        var shown = threadIds.Take(maxShow).Select(id => $"`#{id}`");
        var text = string.Join(" ", shown);
        return threadIds.Count > maxShow ? $"{text} 等共 {threadIds.Count} 帖" : text;
    }

    private static string FormatActor(ulong actorId) => actorId == 0 ? "系统/AI" : $"<@{actorId}>";

    private static string BuildEvidenceSnippet(EvidenceSnapshot ev, int maxLength)
    {
        var text = string.IsNullOrWhiteSpace(ev.Content)
            ? (ev.MediaSummary is not null ? $"[{ev.MediaSummary}]" : "[空文本]")
            : Flatten(ev.Content, maxLength);
        if (ev.MediaSummary is not null && !string.IsNullOrWhiteSpace(ev.Content))
        {
            text += $" [{ev.MediaSummary}]";
        }

        return text;
    }

    private static string FormatAutoExecuteCriteria(TriageSnapshot? triage) =>
        triage?.Council is { IsUnanimousEscalate: true }
            ? $"前 {PunishmentTierTable.ReminderOnlyMaxTier} 次提醒档 + MAGI 3:0 · {triage.Confidence}"
            : $"前 {PunishmentTierTable.ReminderOnlyMaxTier} 次提醒档 + AI {triage?.Confidence ?? TriageConfidence.High} 置信度";

    private static string FormatDeleteInfo(EvidenceSnapshot ev)
    {
        if (ev.DeletedAt is not { } delAt)
        {
            return string.Empty;
        }

        var actor = ev.DeleteActorKind switch
        {
            DeleteActorKind.Self => "自删",
            DeleteActorKind.Moderator => "管理删",
            _ => "来源不明",
        };
        string lifeText;
        if (ev.CreatedAt > DateTimeOffset.MinValue)
        {
            var lifeSec = Math.Max(0, (delAt - ev.CreatedAt).TotalSeconds);
            lifeText = lifeSec < 60
                ? $"{lifeSec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}s"
                : $"{(int)Math.Round(lifeSec)}s";
        }
        else
        {
            lifeText = $"{ev.LifeSeconds ?? 0}s";
        }

        return $" · 🗑️发后{lifeText}删/{actor}";
    }

    private static List<OperationLogGroup> GroupOperationLogs(IReadOnlyList<CaseOperationLog> logs)
    {
        var groups = new List<OperationLogGroup>();
        foreach (var log in logs)
        {
            var repeat = Math.Max(1, log.RepeatCount);
            if (groups.Count > 0)
            {
                var last = groups[^1];
                if (last.Log.ActorId == log.ActorId
                    && string.Equals(last.Log.Action, log.Action, StringComparison.Ordinal)
                    && log.Timestamp >= last.Log.Timestamp
                    && log.Timestamp - last.Log.Timestamp <= TimeSpan.FromHours(1))
                {
                    groups[^1] = new OperationLogGroup(log, last.Count + repeat);
                    continue;
                }
            }

            groups.Add(new OperationLogGroup(log, repeat));
        }

        return groups;
    }

    private static string FormatOperationLogLine(OperationLogGroup group, int maxDetail)
    {
        var repeat = group.Count > 1 ? $" ×{group.Count}" : string.Empty;
        return $"- <t:{group.Log.Timestamp.ToUnixTimeSeconds()}:T> {FormatActor(group.Log.ActorId)} · **{group.Log.Action}{repeat}**：{Flatten(group.Log.Detail, maxDetail)}";
    }

    private static string Flatten(string text, int maxLength)
    {
        var raw = DiscordCustomEmojiRegex.Replace(text ?? string.Empty, m => $":{m.Groups[1].Value}:");
        var single = raw.ReplaceLineEndings(" ").Trim();
        if (single.Length == 0)
        {
            return "（空）";
        }

        return single.Length <= maxLength ? single : TruncateSafe(single, maxLength) + "…";
    }

    private static string TruncateSafe(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var length = Math.Max(0, maxLength);
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }

    private readonly record struct OperationLogGroup(CaseOperationLog Log, int Count);
}
