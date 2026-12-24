using System.Globalization;
using Discord;
using Discord.Interactions;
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
/// 风控审单卡片与 AI 放行灰卡的按钮 / Modal 交互处理器。
/// <para>
/// 每次回调均执行 <see cref="StaffGuard.ValidateReviewComponentAsync"/> 二次鉴权，
/// 且全部交互标注 <c>ignoreGroupNames: true</c>（遵循 project_style.md §4.1 &amp; §4.3）。
/// </para>
/// </summary>
public sealed class ModerationButtonModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly ModerationCaseStore _caseStore;
    private readonly ViolationLedgerService _ledger;
    private readonly ScriptPenaltyService? _scriptPenalties;
    private readonly ModerationWorkflowService _workflow;

    public ModerationButtonModule(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        ModerationCaseStore caseStore,
        ViolationLedgerService ledger,
        ModerationWorkflowService workflow,
        ScriptPenaltyService? scriptPenalties = null)
    {
        _logger = logger.ForContext("AppInteraction.ModerationButtonModule");
        _configLoader = configLoader;
        _caseStore = caseStore;
        _ledger = ledger;
        _scriptPenalties = scriptPenalties;
        _workflow = workflow;
    }

    [ComponentInteraction("mod:approve:*", ignoreGroupNames: true)]
    public async Task ApproveAsync(string caseIdRaw)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (modCase, guildConfig) = await LoadAndAuthorizeAsync(caseIdRaw);
        if (modCase is null || guildConfig is null)
        {
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, modCase, "按建议执行"))
        {
            return;
        }

        var (accepted, error, updated) = await _workflow.ApproveRecommendedAsync(
            modCase.CaseId, Context.User.Id, CancellationToken.None);

        if (!accepted || updated is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "执行失败", "### 无法执行"), ephemeral: true);
            return;
        }

        track.Info("管理员一键审批执行: Case={Case}, ActorId={ActorId}, Status={Status}",
            updated, Context.User.Id, updated.Status);

        var message = updated.Status == ModerationCaseStatus.PartialFailed
            ? $"单据 {updated} 部分步骤失败，卡片已切换为待重试状态，可点击「重试失败步骤」续跑。"
            : $"单据 {updated} 已按第 {updated.Execution?.AppliedTier} 档执行完毕。";

        await FollowupAsync(
            components: updated.Status == ModerationCaseStatus.PartialFailed
                ? MessagePrefab.AnyNotifier(message, "### 部分步骤失败")
                : MessagePrefab.OperateSuccess(message),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [ComponentInteraction("mod:custom:*", ignoreGroupNames: true)]
    public async Task OpenCustomModalAsync(string caseIdRaw)
    {
        if (!TryParseCaseId(caseIdRaw, out var caseId))
        {
            await RespondAsync(components: MessagePrefab.AnyFail("单据编号格式无效", "### 输入无效"), ephemeral: true);
            return;
        }

        var modCase = _caseStore.GetCase(caseId);
        if (modCase is null)
        {
            await RespondAsync(components: MessagePrefab.AnyFail($"未找到单据 {ModerationCase.FormatId(caseId)}", "### 未找到"), ephemeral: true);
            return;
        }

        var (guildConfig, failure) = await StaffGuard.ValidateReviewComponentAsync(Context, _configLoader, modCase.GuildId);
        if (failure is not null || guildConfig is null)
        {
            await RespondAsync(components: failure ?? MessagePrefab.AuthFail("无权限操作"), ephemeral: true);
            return;
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            _logger.Info(
                "当前运行模式拦截审单交互: Mode={Mode}, Action={Action}, Case={Case}, GuildId={GuildId}, ActorId={ActorId}",
                guildConfig.Mode, "打开自定义执行弹窗", modCase, modCase.GuildId, Context.User.Id);
            await RespondAsync(
                components: MessagePrefab.AnyNotifier(guildConfig.Mode.GetBlockedActionMessage(), "### 当前模式禁止执行"),
                ephemeral: true);
            return;
        }

        if (modCase.Status != ModerationCaseStatus.PendingReview)
        {
            await RespondAsync(components: MessagePrefab.AnyFail($"单据 {modCase} 当前状态为 {modCase.Status}，不可修改执行", "### 状态已变更"), ephemeral: true);
            return;
        }

        var userStatus = _ledger.GetUserStatus(modCase.GuildId, modCase.TargetUserId, guildConfig.Thresholds.CleanResetDays, DateTimeOffset.UtcNow);
        var scriptStatus = _scriptPenalties?.GetUserStatus(modCase.GuildId, modCase.TargetUserId);
        var recommendedTier = PunishmentTierTable.ResolveRecommendedTier(modCase, userStatus, scriptStatus);
        var modal = ModerationModalBuilder.BuildCustomExecutionModal(modCase, recommendedTier);
        await RespondWithModalAsync(modal);
    }

    [ModalInteraction("mod:custom_submit:*", ignoreGroupNames: true)]
    public async Task SubmitCustomModalAsync(string caseIdRaw, ModerationModalBuilder.CustomExecutionModal modal)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (modCase, guildConfig) = await LoadAndAuthorizeAsync(caseIdRaw);
        if (modCase is null || guildConfig is null)
        {
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, modCase, "自定义/跳级执行"))
        {
            return;
        }

        if (!int.TryParse(modal.Tier?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var tier)
            || tier is < 1 or > PunishmentTierTable.MaxTier)
        {
            await FollowupAsync(
                components: MessagePrefab.AnyFail($"处罚档位必须是 1 到 {PunishmentTierTable.MaxTier} 之间的整数", "### 输入无效"),
                ephemeral: true);
            return;
        }

        if (!PunishmentTierTable.TryParseCustomTimeoutOverride(
                modal.Timeout, out var customTimeoutMinutes, out var disableTimeout, out var timeoutError))
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(timeoutError, "### 输入无效"), ephemeral: true);
            return;
        }

        if (!PunishmentTierTable.TryParseCustomThreadOverride(
                modal.ThreadAction, out var customThreadAction, out var customThreadDuration, out var customThreadPermanent, out var threadError))
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(threadError, "### 输入无效"), ephemeral: true);
            return;
        }

        var (accepted, error, updated) = await _workflow.ApproveCustomAsync(
            caseId: modCase.CaseId,
            actorId: Context.User.Id,
            tier: tier,
            customReason: modal.Reason,
            customTimeoutMinutes: customTimeoutMinutes,
            disableTimeout: disableTimeout,
            customThreadAction: customThreadAction,
            customThreadDurationMinutes: customThreadDuration,
            customThreadPermanent: customThreadPermanent,
            cancellationToken: CancellationToken.None);

        if (!accepted || updated is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "执行失败", "### 无法执行"), ephemeral: true);
            return;
        }

        track.Info("管理员自定义/跳级执行: Case={Case}, ActorId={ActorId}, Tier={Tier}, Status={Status}",
            updated, Context.User.Id, tier, updated.Status);

        var message = updated.Status == ModerationCaseStatus.PartialFailed
            ? $"单据 {updated} 部分步骤失败，可点击卡片上的「重试失败步骤」续跑。"
            : $"单据 {updated} 已按自定义设置（第 {tier} 档）执行完毕。";

        await FollowupAsync(
            components: updated.Status == ModerationCaseStatus.PartialFailed
                ? MessagePrefab.AnyNotifier(message, "### 部分步骤失败")
                : MessagePrefab.OperateSuccess(message),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [ComponentInteraction("mod:dismiss:*", ignoreGroupNames: true)]
    public async Task DismissAsync(string caseIdRaw)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (modCase, guildConfig) = await LoadAndAuthorizeAsync(caseIdRaw);
        if (modCase is null || guildConfig is null)
        {
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, modCase, "误报忽略"))
        {
            return;
        }

        var (accepted, error, updated) = await _workflow.DismissByStaffAsync(
            modCase.CaseId, Context.User.Id, CancellationToken.None);

        if (!accepted || updated is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "忽略失败", "### 无法操作"), ephemeral: true);
            return;
        }

        track.Info("管理员判定误报忽略: Case={Case}, ActorId={ActorId}", updated, Context.User.Id);
        await FollowupAsync(
            components: MessagePrefab.OperateSuccess($"单据 {updated} 已标记为误报忽略，未记入违规账本。"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [ComponentInteraction("mod:evidence:*", ignoreGroupNames: true)]
    public async Task ShowEvidenceAsync(string caseIdRaw)
    {
        await DeferAsync(ephemeral: true);

        var (modCase, _) = await LoadAndAuthorizeAsync(caseIdRaw);
        if (modCase is null)
        {
            return;
        }

        var card = ModerationCardBuilder.BuildEvidenceDetailCard(modCase);
        await FollowupAsync(components: card, allowedMentions: AllowedMentions.None, ephemeral: true);
    }

    [ComponentInteraction("mod:council:*", ignoreGroupNames: true)]
    public async Task ShowCouncilTranscriptAsync(string caseIdRaw)
    {
        await DeferAsync(ephemeral: true);

        var (modCase, _) = await LoadAndAuthorizeAsync(caseIdRaw);
        if (modCase is null)
        {
            return;
        }

        var card = ModerationCardBuilder.BuildCouncilTranscriptCard(modCase);
        await FollowupAsync(components: card, allowedMentions: AllowedMentions.None, ephemeral: true);
    }

    [ComponentInteraction("mod:reopen:*", ignoreGroupNames: true)]
    public async Task ReopenAsync(string caseIdRaw)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (modCase, guildConfig) = await LoadAndAuthorizeAsync(caseIdRaw);
        if (modCase is null || guildConfig is null)
        {
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, modCase, "人工捞回转审"))
        {
            return;
        }

        var (accepted, error, updated) = await _workflow.ReopenAiDismissedAsync(
            modCase.CaseId, Context.User.Id, CancellationToken.None);

        if (!accepted || updated is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "捞回失败", "### 无法操作"), ephemeral: true);
            return;
        }

        track.Info("管理员人工捞回 AI 放行记录: Case={Case}, ActorId={ActorId}", updated, Context.User.Id);
        await FollowupAsync(
            components: MessagePrefab.OperateSuccess($"单据 {updated} 已转入管理审批频道，请前往审批卡片继续处理。"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [ComponentInteraction("mod:retry:*", ignoreGroupNames: true)]
    public async Task RetryAsync(string caseIdRaw)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (modCase, guildConfig) = await LoadAndAuthorizeAsync(caseIdRaw);
        if (modCase is null || guildConfig is null)
        {
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, modCase, "重试失败步骤"))
        {
            return;
        }

        var (accepted, error, updated) = await _workflow.RetryFailedCaseAsync(
            modCase.CaseId, Context.User.Id, CancellationToken.None);

        if (!accepted || updated is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "重试失败", "### 无法重试"), ephemeral: true);
            return;
        }

        track.Info("管理员重试失败步骤: Case={Case}, ActorId={ActorId}, Status={Status}",
            updated, Context.User.Id, updated.Status);

        var message = updated.Status == ModerationCaseStatus.Executed
            ? $"单据 {updated} 重试成功，已全部执行完毕。"
            : $"单据 {updated} 仍有部分步骤未成功，请查看卡片详情后重试或人工接管。";

        await FollowupAsync(
            components: updated.Status == ModerationCaseStatus.Executed
                ? MessagePrefab.OperateSuccess(message)
                : MessagePrefab.AnyNotifier(message, "### 仍有失败步骤"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [ComponentInteraction("mod:resolve:*", ignoreGroupNames: true)]
    public async Task MarkResolvedAsync(string caseIdRaw)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        await DeferAsync(ephemeral: true);

        var (modCase, guildConfig) = await LoadAndAuthorizeAsync(caseIdRaw);
        if (modCase is null || guildConfig is null)
        {
            return;
        }

        if (await TryRejectByModeAsync(track, guildConfig, modCase, "标记人工接管结案"))
        {
            return;
        }

        var (accepted, error, updated) = await _workflow.MarkManuallyResolvedAsync(
            modCase.CaseId, Context.User.Id, CancellationToken.None);

        if (!accepted || updated is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail(error ?? "操作失败", "### 无法操作"), ephemeral: true);
            return;
        }

        track.Info("管理员标记人工接管结案: Case={Case}, ActorId={ActorId}", updated, Context.User.Id);
        await FollowupAsync(
            components: MessagePrefab.OperateSuccess($"单据 {updated} 已标记为人工接管结案。"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    private async Task<(ModerationCase? Case, GuildConfig? Config)> LoadAndAuthorizeAsync(string caseIdRaw)
    {
        if (!TryParseCaseId(caseIdRaw, out var caseId))
        {
            await FollowupAsync(components: MessagePrefab.AnyFail("单据编号格式无效", "### 输入无效"), ephemeral: true);
            return (null, null);
        }

        var modCase = _caseStore.GetCase(caseId);
        if (modCase is null)
        {
            await FollowupAsync(components: MessagePrefab.AnyFail($"未找到单据 {ModerationCase.FormatId(caseId)}", "### 未找到"), ephemeral: true);
            return (null, null);
        }

        var (guildConfig, failure) = await StaffGuard.ValidateReviewComponentAsync(Context, _configLoader, modCase.GuildId);
        if (failure is not null || guildConfig is null)
        {
            await FollowupAsync(components: failure ?? MessagePrefab.AuthFail("无权限操作"), ephemeral: true);
            return (null, null);
        }

        return (modCase, guildConfig);
    }

    private async Task<bool> TryRejectByModeAsync(
        TrackScope track,
        GuildConfig guildConfig,
        ModerationCase modCase,
        string actionName)
    {
        if (guildConfig.Mode.AllowsWriteActions())
        {
            return false;
        }

        track.Info(
            "当前运行模式拦截审单交互: Mode={Mode}, Action={Action}, Case={Case}, GuildId={GuildId}, ActorId={ActorId}",
            guildConfig.Mode, actionName, modCase, modCase.GuildId, Context.User.Id);
        await FollowupAsync(
            components: MessagePrefab.AnyNotifier(guildConfig.Mode.GetBlockedActionMessage(), "### 当前模式禁止执行"),
            ephemeral: true);
        return true;
    }

    private static bool TryParseCaseId(string raw, out int caseId) =>
        int.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out caseId) && caseId > 0;
}
