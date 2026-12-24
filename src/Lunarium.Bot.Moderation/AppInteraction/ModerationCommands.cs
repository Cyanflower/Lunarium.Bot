using System.Globalization;
using System.Text;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Moderation.Component;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.AppInteraction;

/// <summary>
/// <c>/风控</c> 管理斜杠命令：查询 / 处罚 / 撤销 / 清零。
/// </summary>
[Group("风控", "论坛防刷屏与反恶意顶帖风控管理")]
public sealed class ModerationCommands : InteractionModuleBase<SocketInteractionContext>
{
    private const int MaxReasonLength = 200;

    private readonly ILogger _logger;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly ViolationLedgerService _ledger;
    private readonly ScriptPenaltyService? _scriptPenalties;
    private readonly ModerationWorkflowService _workflow;

    public ModerationCommands(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        ViolationLedgerService ledger,
        ModerationWorkflowService workflow,
        ScriptPenaltyService? scriptPenalties = null)
    {
        _logger = logger.ForContext("AppInteraction.ModerationCommands");
        _configLoader = configLoader;
        _ledger = ledger;
        _scriptPenalties = scriptPenalties;
        _workflow = workflow;
    }

    [SlashCommand("查询", "查询某用户的有效违规次数、清零时间与历史记录")]
    public async Task QueryAsync(
        [Summary("用户", "要查询的目标用户")] IUser user)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (guildConfig, failure) = await StaffGuard.ValidateSlashCommandAsync(Context, _configLoader);
        if (failure is not null || guildConfig is null || Context.Guild is null)
        {
            await FollowupAsync(components: failure ?? MessagePrefab.AuthFail("无权限操作"), ephemeral: true);
            return;
        }

        var status = _ledger.GetUserStatus(
            Context.Guild.Id,
            user.Id,
            guildConfig.Thresholds.CleanResetDays,
            DateTimeOffset.UtcNow);
        var scriptStatus = _scriptPenalties?.GetUserStatus(Context.Guild.Id, user.Id);

        track.Info("查询风控档案: GuildId={GuildId}, TargetUserId={TargetUserId}, ActorId={ActorId}, Streak={Streak}, ScriptCount={ScriptCount}",
            Context.Guild.Id, user.Id, Context.User.Id, status.ActiveStreakCount, scriptStatus?.ActiveRecordCount ?? 0);

        var card = ModerationCardBuilder.BuildUserQueryCard(
            Context.Guild.Name,
            user.Id,
            status,
            guildConfig.Thresholds.CleanResetDays,
            scriptStatus);

        await FollowupAsync(components: card, allowedMentions: AllowedMentions.None, ephemeral: true);
    }

    [SlashCommand("处罚", "手动发起风控处罚（支持反规避跳级与自定义禁言/归档/锁帖时长）")]
    public async Task PunishAsync(
        [Summary("用户", "目标用户")] IUser user,
        [Summary("档位", "处罚档位（1~8）"), MinValue(1), MaxValue(PunishmentTierTable.MaxTier)] int tier,
        [Summary("原因", "处罚原因（不超过 200 字）")] string reason,
        [Summary("涉事帖子", "可选，多个帖子用空格或逗号分隔（支持 ID、提及或链接）")] string? threads = null,
        [Summary("op附加处罚", "是否按 OP 档位对涉事帖子施加优先归档或锁帖（默认否）")] bool applyOpThreadPenalty = false,
        [Summary("自定义禁言时长", "可选，如 30m、12h、7d、0=不禁言；留空按档位默认")] string? customTimeout = null,
        [Summary("自定义帖处理", "可选，如 不处理、优先归档 7d、优先归档 永久、锁帖 72h")] string? customThreadAction = null)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (guildConfig, failure) = await StaffGuard.ValidateSlashCommandAsync(Context, _configLoader);
        if (failure is not null || guildConfig is null || Context.Guild is null)
        {
            await FollowupAsync(components: failure ?? MessagePrefab.AuthFail("无权限操作"), ephemeral: true);
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, "/风控 处罚"))
        {
            return;
        }

        var trimmedReason = reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length == 0 || trimmedReason.Length > MaxReasonLength)
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"原因不能为空且不能超过 {MaxReasonLength} 字", "### 输入无效"),
                ephemeral: true);
            return;
        }

        if (!PunishmentTierTable.TryParseThreadTargets(threads, Context.Guild.Id, out var threadIds, out var threadsError))
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(threadsError, "### 输入无效"), ephemeral: true);
            return;
        }

        if (!PunishmentTierTable.TryParseCustomTimeoutOverride(
                customTimeout, out var customTimeoutMins, out var disableTimeout, out var timeoutError))
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(timeoutError, "### 输入无效"), ephemeral: true);
            return;
        }

        if (!PunishmentTierTable.TryParseCustomThreadOverride(
                customThreadAction, out var parsedThreadAct, out var customThreadMins, out var customThreadPerm, out var threadActError))
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(threadActError, "### 输入无效"), ephemeral: true);
            return;
        }

        var needThreads = applyOpThreadPenalty
                          || (parsedThreadAct is { } act && act != ThreadEnforcementAction.None);
        if (needThreads && threadIds.Count == 0)
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail("已指定帖子优先归档或锁帖，但未提供涉事帖子 ID/链接", "### 输入无效"),
                ephemeral: true);
            return;
        }

        var displayName = (user as SocketGuildUser)?.DisplayName ?? user.GlobalName ?? user.Username;
        var (accepted, error, modCase) = await _workflow.CreateAndExecuteManualCaseAsync(
            guildId: Context.Guild.Id,
            targetUserId: user.Id,
            targetDisplayName: displayName,
            actorId: Context.User.Id,
            tier: tier,
            reason: trimmedReason,
            involvedThreadIds: threadIds,
            applyOpThreadPenalty: applyOpThreadPenalty,
            customTimeoutMinutes: customTimeoutMins,
            disableTimeout: disableTimeout,
            customThreadAction: parsedThreadAct,
            customThreadDurationMinutes: customThreadMins,
            customThreadPermanent: customThreadPerm,
            cancellationToken: CancellationToken.None);

        if (!accepted || modCase is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "手动处罚失败", "### 执行失败"), ephemeral: true);
            return;
        }

        track.Info("执行手动处罚: GuildId={GuildId}, Case={Case}, TargetUserId={TargetUserId}, ActorId={ActorId}, Tier={Tier}, Status={Status}",
            Context.Guild.Id, modCase, user.Id, Context.User.Id, tier, modCase.Status);

        var sb = new StringBuilder();
        sb.AppendLine($"单据 **{modCase}** 已处理（状态：{modCase.Status}）");
        sb.AppendLine($"- 对象: <@{user.Id}>");
        sb.AppendLine($"- 档位: 第 {tier} 档");
        if (modCase.Execution is { } exec)
        {
            sb.AppendLine($"- 用户侧: {exec.UserStep.Detail}");
            if (exec.UserStep.DmFailed)
            {
                sb.AppendLine("- ⚠️ DM 提醒发送失败（未发公开回退）");
            }

            if (exec.LedgerRecordId is { } rid)
            {
                sb.AppendLine($"- 违规账本: `{ViolationRecord.FormatId(rid)}`");
            }

            if (exec.ThreadSteps.Count > 0)
            {
                var okCount = exec.ThreadSteps.Count(s => s.Status is ExecutionStepStatus.Succeeded or ExecutionStepStatus.SucceededWithWarning);
                sb.AppendLine($"- 涉事帖 Archive RPC: {okCount}/{exec.ThreadSteps.Count} 已处理");
            }
        }

        if (modCase.Status == ModerationCaseStatus.PartialFailed)
        {
            sb.AppendLine("⚠️ 存在失败步骤，请在管理审单频道卡片上点击「重试失败步骤」。");
        }

        await FollowupAsync(
            components: modCase.Status == ModerationCaseStatus.PartialFailed
                ? MessagePrefab.AnyNotifier(sb.ToString(), "### 部分步骤失败")
                : MessagePrefab.OperateSuccess(sb.ToString()),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [SlashCommand("撤销", "撤销指定编号的违规记录并重算有效次数")]
    public async Task RevokeAsync(
        [Summary("记录编号", "例如 V-00001 或纯数字 1")] string recordIdRaw,
        [Summary("原因", "撤销原因（不超过 200 字）")] string reason,
        [Summary("解除禁言", "是否同时解除该用户当前的 Discord 禁言（默认否）")] bool removeTimeout = false)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (guildConfig, failure) = await StaffGuard.ValidateSlashCommandAsync(Context, _configLoader);
        if (failure is not null || guildConfig is null || Context.Guild is null)
        {
            await FollowupAsync(components: failure ?? MessagePrefab.AuthFail("无权限操作"), ephemeral: true);
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, "/风控 撤销"))
        {
            return;
        }

        if (!TryParseRecordId(recordIdRaw, out var recordId))
        {
            await FollowupAsync(components: MessagePrefab.AnyFail("记录编号格式无效，示例：V-00001 或 1", "### 输入无效"), ephemeral: true);
            return;
        }

        var trimmedReason = reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length == 0 || trimmedReason.Length > MaxReasonLength)
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"原因不能为空且不能超过 {MaxReasonLength} 字", "### 输入无效"),
                ephemeral: true);
            return;
        }

        var (success, error, record, timeoutNote) = await _workflow.RevokeRecordAsync(
            Context.Guild.Id,
            recordId,
            Context.User.Id,
            trimmedReason,
            removeTimeout,
            CancellationToken.None);

        if (!success || record is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "撤销失败", "### 无法撤销"), ephemeral: true);
            return;
        }

        var updatedStatus = _ledger.GetUserStatus(
            Context.Guild.Id,
            record.UserId,
            guildConfig.Thresholds.CleanResetDays,
            DateTimeOffset.UtcNow);

        track.Info("撤销违规记录: GuildId={GuildId}, RecordId={RecordId}, TargetUserId={TargetUserId}, ActorId={ActorId}",
            Context.Guild.Id, recordId, record.UserId, Context.User.Id);

        var sb = new StringBuilder();
        sb.AppendLine($"已撤销记录 `{ViolationRecord.FormatId(record.RecordId)}`");
        sb.AppendLine($"- 用户: <@{record.UserId}>");
        sb.AppendLine($"- 重算后有效违规次数: **{updatedStatus.ActiveStreakCount} 次**（下次推荐第 {updatedStatus.RecommendedTier} 档）");
        if (!string.IsNullOrWhiteSpace(timeoutNote))
        {
            sb.AppendLine($"- 联动处理: {timeoutNote}");
        }

        if (!string.IsNullOrWhiteSpace(record.ThreadActionsSummary))
        {
            sb.AppendLine("- 提示: 帖子归档/锁帖状态不会自动回退，如需解除请使用 `/优先归档 移除` 或 `/锁帖 解锁`");
        }

        await FollowupAsync(
            components: MessagePrefab.OperateSuccess(sb.ToString()),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [SlashCommand("清零", "手工清零某用户当前活跃违规计数（保留历史审计记录）")]
    public async Task ResetAsync(
        [Summary("用户", "目标用户")] IUser user,
        [Summary("原因", "清零原因（不超过 200 字）")] string reason)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (guildConfig, failure) = await StaffGuard.ValidateSlashCommandAsync(Context, _configLoader);
        if (failure is not null || guildConfig is null || Context.Guild is null)
        {
            await FollowupAsync(components: failure ?? MessagePrefab.AuthFail("无权限操作"), ephemeral: true);
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, "/风控 清零"))
        {
            return;
        }

        var trimmedReason = reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length == 0 || trimmedReason.Length > MaxReasonLength)
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"原因不能为空且不能超过 {MaxReasonLength} 字", "### 输入无效"),
                ephemeral: true);
            return;
        }

        var (accepted, error, _) = await _workflow.ResetUserLedgerAsync(Context.Guild.Id, user.Id, Context.User.Id, trimmedReason);
        if (!accepted)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "清零失败", "### 无法操作"), ephemeral: true);
            return;
        }

        track.Info("手工清零违规计数: GuildId={GuildId}, TargetUserId={TargetUserId}, ActorId={ActorId}",
            Context.Guild.Id, user.Id, Context.User.Id);

        await FollowupAsync(
            components: MessagePrefab.OperateSuccess($"已清零 <@{user.Id}> 的当前有效违规计数（历史记录保留用于审计）。"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    private async Task<bool> TryRejectByModeAsync(TrackScope track, GuildConfig guildConfig, string commandName)
    {
        if (guildConfig.Mode.AllowsWriteActions())
        {
            return false;
        }

        track.Info(
            "当前运行模式拦截管理命令: Mode={Mode}, Command={Command}, GuildId={GuildId}, ActorId={ActorId}",
            guildConfig.Mode, commandName, Context.Guild?.Id, Context.User.Id);
        await FollowupAsync(
            components: MessagePrefab.AnyNotifier(guildConfig.Mode.GetBlockedActionMessage(), "### 当前模式禁止执行"),
            ephemeral: true);
        return true;
    }

    private static bool TryParseRecordId(string raw, out int recordId)
    {
        recordId = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("V-", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..];
        }

        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out recordId) && recordId > 0;
    }
}
