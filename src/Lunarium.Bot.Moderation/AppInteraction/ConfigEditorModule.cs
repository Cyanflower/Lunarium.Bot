using System.Globalization;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Moderation.InteractionSession;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.AppInteraction;

/// <summary>
/// <c>/维护 编辑配置</c> 交互面板的按钮与模态窗处理器（CustomId 前缀：<c>modcfg:*:*</c>）。
/// <para>
/// 每次回调均验证会话归属、同服务器上下文与 <see cref="StaffGuard.ValidateConfigEditorAsync"/> 二次鉴权，
/// 写回统一走 <see cref="ConfigLoader{T}.TryUpdate"/>（仅更新当前服务器的 <c>GuildConfigs[guildId]</c>），
/// 成功落盘时同时写入 <c>Audit.ConfigEditor</c> 审计日志。
/// </para>
/// </summary>
public sealed class ConfigEditorModule : InteractionModuleBase<SocketInteractionContext>
{
    internal const string FieldRolesStaff = "rolesStaff";
    internal const string FieldRolesExempt = "rolesExempt";
    internal const string FieldMonitorForums = "monitorForums";
    internal const string FieldChannelReview = "chReview";
    internal const string FieldChannelAuditLog = "chAuditLog";
    internal const string FieldChannelPublicity = "chPublicity";
    internal const string FieldChannelStaffCmd = "chStaffCmd";
    internal const string FieldChannelAppeal = "chAppeal";

    internal const string FieldMinSubstantiveChars = "minChars";
    internal const string FieldBurstMergeMinutes = "burstMerge";
    internal const string FieldOpReplyExempt = "opReplyExempt";
    internal const string FieldCleanResetDays = "cleanReset";
    internal const string FieldReviewTimeoutMinutes = "reviewTimeout";

    internal const string FieldNonOpSinglePerHour = "nonOpPerHour";
    internal const string FieldNonOpSinglePerDay = "nonOpPerDay";
    internal const string FieldCrossThreadWindow = "crossWin";
    internal const string FieldCrossThreadCount = "crossCnt";

    internal const string FieldNewThreadMaxAgeDays = "newMaxAge";
    internal const string FieldNewThreadMaxPerHour = "newPerHour";
    internal const string FieldNewThreadMaxPerDay = "newPerDay";
    internal const string FieldOldImmediateCooldown = "oldImmCd";
    internal const string FieldOldSoftCooldown = "oldSoftCd";

    internal const string FieldRhythmAWindow = "rhythmAWin";
    internal const string FieldRhythmAMax = "rhythmAMax";
    internal const string FieldRhythmBWindow = "rhythmBWin";
    internal const string FieldRhythmBMax = "rhythmBMax";

    private readonly ILogger _logger;
    private readonly ILogger _audit;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly SessionManager _sessionManager;

    public ConfigEditorModule(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        SessionManager sessionManager)
    {
        _logger = logger.ForContext("AppInteraction.ConfigEditorModule");
        _audit = logger.ForContext("Audit.ConfigEditor");
        _configLoader = configLoader;
        _sessionManager = sessionManager;
    }

    [ComponentInteraction("modcfg:*:*", ignoreGroupNames: true)]
    public async Task HandleComponentAsync(string action, string sessionId)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (Context.Interaction is not SocketMessageComponent component)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是消息组件交互"), ephemeral: true);
                return;
            }

            if (!TryGetOwnedSession(track, action, sessionId, out var session, out var sessionError))
            {
                await RespondAsync(components: MessagePrefab.AuthFail(sessionError), ephemeral: true);
                return;
            }

            var authFailure = await StaffGuard.ValidateConfigEditorAsync(Context, _configLoader, session.Context.GuildId);
            if (authFailure is not null)
            {
                track.Warning("配置面板组件二次鉴权未通过: Action={Action}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}, SessionId={SessionId}",
                    action, session.Context.GuildId, Context.Channel?.Id, Context.User.Id, session.SessionId);
                await RespondAsync(components: authFailure, ephemeral: true);
                return;
            }

            if (session.IsFinished)
            {
                await RespondAsync(components: MessagePrefab.AnyNotifier("该配置编辑会话已结束", "### 会话已结束"), ephemeral: true);
                return;
            }

            if (string.Equals(action, ModerationConfigEditorSession.ActionCancel, StringComparison.Ordinal))
            {
                if (!session.TryCancel())
                {
                    await RespondAsync(components: MessagePrefab.AnyNotifier("该配置编辑会话正在应用或已结束", "### 会话已锁定"), ephemeral: true);
                    return;
                }

                track.Info("取消风控配置编辑: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                    session.Context.GuildId, Context.User.Id, session.SessionId);
                _sessionManager.TryRemove(session.SessionId);
                await UpdatePanelAsync(component, session);
                return;
            }

            if (!_configLoader.Value.DeployerConfig.AllowModifyByInteraction)
            {
                track.Warning("配置修改已被关闭，拦截编辑操作: Action={Action}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                    action, session.Context.GuildId, Context.User.Id, session.SessionId);
                await RespondAsync(components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改"), ephemeral: true);
                return;
            }

            var customId = new CustomId(ModerationConfigEditorSession.ScopeName, action, session.SessionId);

            switch (action)
            {
                case ModerationConfigEditorSession.ActionSetModeActive:
                    session.SetMode(ModerationMode.Active);
                    track.Info("切换风控运行模式草稿: Mode={Mode}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        ModerationMode.Active, session.Context.GuildId, Context.User.Id, session.SessionId);
                    await UpdatePanelAsync(component, session);
                    return;

                case ModerationConfigEditorSession.ActionSetModeObserve:
                    session.SetMode(ModerationMode.ObserveOnly);
                    track.Info("切换风控运行模式草稿: Mode={Mode}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        ModerationMode.ObserveOnly, session.Context.GuildId, Context.User.Id, session.SessionId);
                    await UpdatePanelAsync(component, session);
                    return;

                case ModerationConfigEditorSession.ActionSetModeReadOnly:
                    session.SetMode(ModerationMode.ReadOnly);
                    track.Info("切换风控运行模式草稿: Mode={Mode}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        ModerationMode.ReadOnly, session.Context.GuildId, Context.User.Id, session.SessionId);
                    await UpdatePanelAsync(component, session);
                    return;

                case ModerationConfigEditorSession.ActionToggleAutoNotify:
                    session.ToggleAutoNotify();
                    track.Info("切换自动提醒草稿: AutoNotify={AutoNotify}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        session.Snapshot.AutoNotify, session.Context.GuildId, Context.User.Id, session.SessionId);
                    await UpdatePanelAsync(component, session);
                    return;

                case ModerationConfigEditorSession.ActionToggleTriageMode:
                    session.ToggleTriageMode();
                    track.Info("切换 AI 预审模式草稿: TriageMode={TriageMode}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        session.Snapshot.TriageMode, session.Context.GuildId, Context.User.Id, session.SessionId);
                    await UpdatePanelAsync(component, session);
                    return;

                case ModerationConfigEditorSession.ActionEditRoles:
                    await RespondWithModalAsync(BuildRolesModal(customId, session.Snapshot));
                    return;

                case ModerationConfigEditorSession.ActionEditForums:
                    await RespondWithModalAsync(BuildForumsModal(customId, session.Snapshot));
                    return;

                case ModerationConfigEditorSession.ActionEditChannels:
                    await RespondWithModalAsync(BuildChannelsModal(customId, session.Snapshot));
                    return;

                case ModerationConfigEditorSession.ActionEditBase:
                    await RespondWithModalAsync(BuildBaseThresholdsModal(customId, session.Snapshot));
                    return;

                case ModerationConfigEditorSession.ActionEditNonOp:
                    await RespondWithModalAsync(BuildNonOpThresholdsModal(customId, session.Snapshot.Thresholds));
                    return;

                case ModerationConfigEditorSession.ActionEditOpSingle:
                    await RespondWithModalAsync(BuildOpSingleThresholdsModal(customId, session.Snapshot.Thresholds));
                    return;

                case ModerationConfigEditorSession.ActionEditOpRhythm:
                    await RespondWithModalAsync(BuildOpRhythmThresholdsModal(customId, session.Snapshot.Thresholds));
                    return;

                case ModerationConfigEditorSession.ActionResetDefaults:
                    session.ResetThresholdsToDefault();
                    track.Info("重置风控阈值草稿为默认值: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        session.Context.GuildId, Context.User.Id, session.SessionId);
                    await UpdatePanelAsync(component, session);
                    return;

                case ModerationConfigEditorSession.ActionApply:
                    await ApplyAsync(track, component, session);
                    return;

                default:
                    track.Warning("收到未注册的配置面板操作: Action={Action}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        action, Context.Guild?.Id, Context.User.Id, sessionId);
                    await RespondAsync(components: MessagePrefab.FunctionFail($"未注册的 Action: {action}"), ephemeral: true);
                    return;
            }
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理风控配置面板交互异常: Action={Action}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}, SessionId={SessionId}",
                action, Context.Guild?.Id, Context.Channel?.Id, Context.User.Id, sessionId);
        }
    }

    [ModalInteraction("modcfg:*:*", ignoreGroupNames: true)]
    public async Task HandleModalAsync(string action, string sessionId, ModerationConfigEditorModal shell)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (Context.Interaction is not SocketModal modal)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是模态窗交互"), ephemeral: true);
                return;
            }

            if (!TryGetOwnedSession(track, action, sessionId, out var session, out var sessionError))
            {
                await RespondAsync(components: MessagePrefab.AuthFail(sessionError), ephemeral: true);
                return;
            }

            var authFailure = await StaffGuard.ValidateConfigEditorAsync(Context, _configLoader, session.Context.GuildId);
            if (authFailure is not null)
            {
                track.Warning("配置面板模态窗二次鉴权未通过: Action={Action}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}, SessionId={SessionId}",
                    action, session.Context.GuildId, Context.Channel?.Id, Context.User.Id, session.SessionId);
                await RespondAsync(components: authFailure, ephemeral: true);
                return;
            }

            if (session.IsFinished)
            {
                await RespondAsync(components: MessagePrefab.AnyNotifier("该配置编辑会话已结束", "### 会话已结束"), ephemeral: true);
                return;
            }

            if (!_configLoader.Value.DeployerConfig.AllowModifyByInteraction)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改"), ephemeral: true);
                return;
            }

            if (!TryApplyModalSubmission(action, modal.Data, session, out var error))
            {
                track.Warning("配置模态窗输入校验失败: Action={Action}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}, Reason={Reason}",
                    action, session.Context.GuildId, Context.User.Id, session.SessionId, error);
                await RespondAsync(components: MessagePrefab.AnyFail(error, "### 输入无效"), ephemeral: true);
                return;
            }

            track.Info("已更新风控配置草稿: Action={Action}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                action, session.Context.GuildId, Context.User.Id, session.SessionId);

            await modal.UpdateAsync(msg =>
            {
                msg.Components = session.Render();
                msg.AllowedMentions = AllowedMentions.None;
            });
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理风控配置模态窗异常: Action={Action}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}, SessionId={SessionId}",
                action, Context.Guild?.Id, Context.Channel?.Id, Context.User.Id, sessionId);
        }
    }

    private async Task ApplyAsync(
        TrackScope track,
        SocketMessageComponent component,
        ModerationConfigEditorSession session)
    {
        var guildId = session.Context.GuildId;

        if (!_configLoader.Value.DeployerConfig.AllowModifyByInteraction)
        {
            track.Warning("应用风控配置被拒绝（未开启交互修改）: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                guildId, Context.User.Id, session.SessionId);
            await RespondAsync(components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改"), ephemeral: true);
            return;
        }

        // 落盘前再次校验权限（遵循 project_style.md §4.3）
        var authFailure = await StaffGuard.ValidateConfigEditorAsync(Context, _configLoader, guildId);
        if (authFailure is not null)
        {
            track.Warning("应用风控配置二次鉴权未通过: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                guildId, Context.User.Id, session.SessionId);
            await RespondAsync(components: authFailure, ephemeral: true);
            return;
        }

        if (!session.TryBeginApply())
        {
            await RespondAsync(components: MessagePrefab.AnyNotifier("该配置编辑会话正在应用或已结束", "### 会话已锁定"), ephemeral: true);
            return;
        }

        IReadOnlyList<string> errors;
        try
        {
            errors = ApplySessionToConfig(_configLoader, session);
        }
        catch
        {
            session.EndApply(succeeded: false);
            throw;
        }

        if (errors.Count > 0)
        {
            session.EndApply(succeeded: false);
            track.Warning("应用风控配置校验/写回失败: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}, Errors={Errors}",
                guildId, Context.User.Id, session.SessionId, string.Join(" | ", errors));

            var reason = errors.Count == 1
                ? errors[0]
                : string.Join('\n', errors.Select((item, index) => $"{index + 1}. {item}"));

            await RespondAsync(components: MessagePrefab.FunctionFail(reason), ephemeral: true);
            return;
        }

        session.EndApply(succeeded: true);
        _sessionManager.TryRemove(session.SessionId);

        var applied = session.BuildConfig();
        track.Info(
            "风控配置已应用: GuildId={GuildId}, UserId={UserId}, IsNew={IsNew}, SessionId={SessionId}, Mode={Mode}, TriageMode={TriageMode}, AutoNotify={AutoNotify}, ReviewTimeoutMinutes={ReviewTimeoutMinutes}, ForumCount={ForumCount}, StaffRoleCount={StaffRoleCount}, ExemptRoleCount={ExemptRoleCount}, ReviewChannel={ReviewChannel}, AuditLogChannel={AuditLogChannel}, PublicityChannel={PublicityChannel}, StaffCommandChannel={StaffCommandChannel}, AppealChannel={AppealChannel}",
            guildId, Context.User.Id, session.Context.IsNew, session.SessionId, applied.Mode, applied.TriageMode, applied.AutoNotify, applied.ReviewTimeoutMinutes,
            applied.MonitorForumChannelIds.Count, applied.StaffRoleIds.Count, applied.ExemptRoleIds.Count,
            applied.ReviewChannelId, applied.AuditLogChannelId, applied.PublicityChannelId, applied.StaffCommandChannelId, applied.AppealChannelId);

        _audit.Info(
            "风控配置变更已落盘: GuildId={GuildId}, ActorId={ActorId}, IsNew={IsNew}, Mode={Mode}, TriageMode={TriageMode}, AutoNotify={AutoNotify}, ReviewTimeoutMinutes={ReviewTimeoutMinutes}, ForumCount={ForumCount}, StaffRoleCount={StaffRoleCount}, ExemptRoleCount={ExemptRoleCount}, ReviewChannel={ReviewChannel}, AuditLogChannel={AuditLogChannel}, PublicityChannel={PublicityChannel}, StaffCommandChannel={StaffCommandChannel}, AppealChannel={AppealChannel}",
            guildId, Context.User.Id, session.Context.IsNew, applied.Mode, applied.TriageMode, applied.AutoNotify, applied.ReviewTimeoutMinutes,
            applied.MonitorForumChannelIds.Count, applied.StaffRoleIds.Count, applied.ExemptRoleIds.Count,
            applied.ReviewChannelId, applied.AuditLogChannelId, applied.PublicityChannelId, applied.StaffCommandChannelId, applied.AppealChannelId);

        await UpdatePanelAsync(component, session);
    }

    private bool TryGetOwnedSession(
        TrackScope track,
        string action,
        string sessionId,
        out ModerationConfigEditorSession session,
        out string error)
    {
        session = null!;
        error = string.Empty;

        var parsed = HasPrefixSessionId.TryParse(sessionId);
        if (parsed is null || !ulong.TryParse(parsed.Prefix, out var ownerId))
        {
            track.Error("配置面板无法解析会话前缀: Action={Action}, SessionId={SessionId}, UserId={UserId}",
                action, sessionId, Context.User.Id);
            error = "未能解析会话前缀";
            return false;
        }

        if (ownerId != Context.User.Id)
        {
            track.Warning("非配置面板创建者尝试操作: Action={Action}, SessionId={SessionId}, UserId={UserId}, OwnerId={OwnerId}",
                action, sessionId, Context.User.Id, ownerId);
            error = "非交互创建者不可操作";
            return false;
        }

        if (!_sessionManager.TryGet<ModerationConfigEditorSession>(sessionId, out var found) || found is null)
        {
            track.Warning("配置编辑会话不存在或已过期: Action={Action}, SessionId={SessionId}, UserId={UserId}",
                action, sessionId, Context.User.Id);
            error = "交互已过期，请重新执行 /维护 编辑配置";
            return false;
        }

        session = found;
        return true;
    }

    private static Task UpdatePanelAsync(SocketMessageComponent component, ModerationConfigEditorSession session) =>
        component.UpdateAsync(msg =>
        {
            msg.Components = session.Render();
            msg.AllowedMentions = AllowedMentions.None;
        });

    /// <summary>将会话草稿写回磁盘（仅更新当前服务器的 <c>GuildConfigs[guildId]</c>，不触碰其他节与其他服务器）。</summary>
    internal static IReadOnlyList<string> ApplySessionToConfig(
        ConfigLoader<ModerationConfig> configLoader,
        ModerationConfigEditorSession session)
    {
        var guildId = session.Context.GuildId;
        var candidate = session.BuildConfig();

        return configLoader.TryUpdate(root =>
        {
            root.GuildConfigs ??= new();
            root.GuildConfigs[guildId] = candidate;
        });
    }

    /// <summary>解析并校验各模态窗提交内容，全部合法后原子更新到会话草稿。</summary>
    internal static bool TryApplyModalSubmission(
        string action,
        IModalInteractionData data,
        ModerationConfigEditorSession session,
        out string error)
    {
        error = string.Empty;

        switch (action)
        {
            case ModerationConfigEditorSession.ActionEditRoles:
                session.SetRoles(
                    ParseIds(data, FieldRolesStaff),
                    ParseIds(data, FieldRolesExempt));
                return true;

            case ModerationConfigEditorSession.ActionEditForums:
                session.SetMonitorForumChannelIds(ParseIds(data, FieldMonitorForums));
                return true;

            case ModerationConfigEditorSession.ActionEditChannels:
            {
                if (!TryParseRequiredChannelId(data, FieldChannelReview, out var reviewChannelId))
                {
                    error = "请选择管理待审频道（必填）";
                    return false;
                }

                var auditLogChannelId = ParseOptionalChannelId(data, FieldChannelAuditLog);
                var publicityChannelId = ParseOptionalChannelId(data, FieldChannelPublicity);
                var staffCommandChannelId = ParseOptionalChannelId(data, FieldChannelStaffCmd);
                var appealChannelId = ParseOptionalChannelId(data, FieldChannelAppeal);

                session.SetChannels(reviewChannelId, auditLogChannelId, publicityChannelId, staffCommandChannelId, appealChannelId);
                return true;
            }

            case ModerationConfigEditorSession.ActionEditBase:
            {
                if (!TryParseInt(data, FieldMinSubstantiveChars, out var minChars)
                    || !ModerationThresholdLimits.IsValidMinSubstantiveChars(minChars))
                {
                    error = $"最低有效字数必须是 {ModerationThresholdLimits.MinSubstantiveCharsMin}–{ModerationThresholdLimits.MinSubstantiveCharsMax} 之间的整数";
                    return false;
                }

                if (!TryParseInt(data, FieldBurstMergeMinutes, out var burstMerge)
                    || !ModerationThresholdLimits.IsValidBurstMergeMinutes(burstMerge))
                {
                    error = $"连发合并窗口必须是 {ModerationThresholdLimits.BurstMergeMinutesMin}–{ModerationThresholdLimits.BurstMergeMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldOpReplyExempt, out var opExempt)
                    || !ModerationThresholdLimits.IsValidOpOtherReplyExemptMinutes(opExempt))
                {
                    error = $"他人回复豁免窗口必须是 {ModerationThresholdLimits.OpOtherReplyExemptMinutesMin}–{ModerationThresholdLimits.OpOtherReplyExemptMinutesMax} 之间的整数（分钟，0 表示不豁免）";
                    return false;
                }

                if (!TryParseInt(data, FieldCleanResetDays, out var cleanReset)
                    || !ModerationThresholdLimits.IsValidCleanResetDays(cleanReset))
                {
                    error = $"无违规清零天数必须是 {ModerationThresholdLimits.CleanResetDaysMin}–{ModerationThresholdLimits.CleanResetDaysMax} 之间的整数（天）";
                    return false;
                }

                if (!TryParseInt(data, FieldReviewTimeoutMinutes, out var reviewTimeout)
                    || !ModerationThresholdLimits.IsValidReviewTimeoutMinutes(reviewTimeout))
                {
                    error = $"审单超时自动关闭必须是 {ModerationThresholdLimits.ReviewTimeoutMinutesMin}–{ModerationThresholdLimits.ReviewTimeoutMinutesMax} 之间的整数（分钟，0 表示关闭）";
                    return false;
                }

                session.SetBaseThresholds(minChars, burstMerge, opExempt, cleanReset, reviewTimeout);
                return true;
            }

            case ModerationConfigEditorSession.ActionEditNonOp:
            {
                if (!TryParseInt(data, FieldNonOpSinglePerHour, out var perHour)
                    || !ModerationThresholdLimits.IsValidNonOpSingleThreadMaxPerHour(perHour))
                {
                    error = $"单帖每小时上限必须是 {ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMin}–{ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMax} 之间的整数";
                    return false;
                }

                if (!TryParseInt(data, FieldNonOpSinglePerDay, out var perDay)
                    || !ModerationThresholdLimits.IsValidNonOpSingleThreadMaxPerDay(perDay))
                {
                    error = $"单帖单日上限必须是 {ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMin}–{ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMax} 之间的整数";
                    return false;
                }

                if (perHour > perDay)
                {
                    error = $"单帖每小时上限（{perHour}）不能大于单日上限（{perDay}）";
                    return false;
                }

                if (!TryParseInt(data, FieldCrossThreadWindow, out var crossWin)
                    || !ModerationThresholdLimits.IsValidCrossThreadWindowMinutes(crossWin))
                {
                    error = $"跨贴扫版窗口必须是 {ModerationThresholdLimits.CrossThreadWindowMinutesMin}–{ModerationThresholdLimits.CrossThreadWindowMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldCrossThreadCount, out var crossCnt)
                    || !ModerationThresholdLimits.IsValidCrossThreadMinThreads(crossCnt))
                {
                    error = $"跨贴扫版触发帖数必须是 {ModerationThresholdLimits.CrossThreadMinThreadsMin}–{ModerationThresholdLimits.CrossThreadMinThreadsMax} 之间的整数";
                    return false;
                }

                session.SetNonOpThresholds(perHour, perDay, crossWin, crossCnt);
                return true;
            }

            case ModerationConfigEditorSession.ActionEditOpSingle:
            {
                if (!TryParseInt(data, FieldNewThreadMaxAgeDays, out var maxAgeDays)
                    || !ModerationThresholdLimits.IsValidNewThreadMaxAgeDays(maxAgeDays))
                {
                    error = $"新帖保护天数必须是 {ModerationThresholdLimits.NewThreadMaxAgeDaysMin}–{ModerationThresholdLimits.NewThreadMaxAgeDaysMax} 之间的整数（天）";
                    return false;
                }

                if (!TryParseInt(data, FieldNewThreadMaxPerHour, out var perHour)
                    || !ModerationThresholdLimits.IsValidNewThreadMaxPerHour(perHour))
                {
                    error = $"新帖每小时上限必须是 {ModerationThresholdLimits.NewThreadMaxPerHourMin}–{ModerationThresholdLimits.NewThreadMaxPerHourMax} 之间的整数";
                    return false;
                }

                if (!TryParseInt(data, FieldNewThreadMaxPerDay, out var perDay)
                    || !ModerationThresholdLimits.IsValidNewThreadMaxPerDay(perDay))
                {
                    error = $"新帖单日上限必须是 {ModerationThresholdLimits.NewThreadMaxPerDayMin}–{ModerationThresholdLimits.NewThreadMaxPerDayMax} 之间的整数";
                    return false;
                }

                if (perHour > perDay)
                {
                    error = $"新帖每小时上限（{perHour}）不能大于单日上限（{perDay}）";
                    return false;
                }

                if (!TryParseInt(data, FieldOldImmediateCooldown, out var immCd)
                    || !ModerationThresholdLimits.IsValidOldThreadImmediateCooldownMinutes(immCd))
                {
                    error = $"老帖立即触发间隔必须是 {ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMin}–{ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldOldSoftCooldown, out var softCd)
                    || !ModerationThresholdLimits.IsValidOldThreadSoftCooldownMinutes(softCd))
                {
                    error = $"老帖容差冷却必须是 {ModerationThresholdLimits.OldThreadSoftCooldownMinutesMin}–{ModerationThresholdLimits.OldThreadSoftCooldownMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (immCd > softCd)
                {
                    error = $"老帖立即触发间隔（{immCd}m）不能大于老帖容差冷却（{softCd}m）";
                    return false;
                }

                session.SetOpSingleThresholds(maxAgeDays, perHour, perDay, immCd, softCd);
                return true;
            }

            case ModerationConfigEditorSession.ActionEditOpRhythm:
            {
                if (!TryParseInt(data, FieldRhythmAWindow, out var winA)
                    || !ModerationThresholdLimits.IsValidOldMultiRhythmAWindowMinutes(winA))
                {
                    error = $"节奏 A 滑窗必须是 {ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMin}–{ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldRhythmAMax, out var maxA)
                    || !ModerationThresholdLimits.IsValidOldMultiRhythmAMaxBumps(maxA))
                {
                    error = $"节奏 A 上限必须是 {ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMin}–{ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMax} 之间的整数";
                    return false;
                }

                if (!TryParseInt(data, FieldRhythmBWindow, out var winB)
                    || !ModerationThresholdLimits.IsValidOldMultiRhythmBWindowMinutes(winB))
                {
                    error = $"节奏 B 滑窗必须是 {ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMin}–{ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldRhythmBMax, out var maxB)
                    || !ModerationThresholdLimits.IsValidOldMultiRhythmBMaxBumps(maxB))
                {
                    error = $"节奏 B 上限必须是 {ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMin}–{ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMax} 之间的整数";
                    return false;
                }

                if (winA >= winB)
                {
                    error = $"节奏 A 滑窗（{winA}m）必须小于节奏 B 滑窗（{winB}m）";
                    return false;
                }

                if (maxA >= maxB)
                {
                    error = $"节奏 A 上限（{maxA}）必须小于节奏 B 上限（{maxB}）";
                    return false;
                }

                session.SetOpRhythmThresholds(winA, maxA, winB, maxB);
                return true;
            }

            default:
                error = $"未注册的 Modal Action: {action}";
                return false;
        }
    }

    internal static Modal BuildRolesModal(CustomId customId, GuildConfig config) =>
        new ModalBuilder()
            .WithTitle("编辑身份组")
            .WithCustomId(customId.ToString())
            .AddSelectMenu(
                label: "管理身份组",
                customId: FieldRolesStaff,
                minValues: 0,
                maxValues: 25,
                required: false,
                type: ComponentType.RoleSelect,
                defaultValues: ToRoleDefaults(config.StaffRoleIds),
                description: "可执行审单按钮、/风控 与编辑配置，并自动豁免检测")
            .AddSelectMenu(
                label: "额外豁免身份组",
                customId: FieldRolesExempt,
                minValues: 0,
                maxValues: 25,
                required: false,
                type: ComponentType.RoleSelect,
                defaultValues: ToRoleDefaults(config.ExemptRoleIds),
                description: "豁免规则检测（例如官方协管或活动账号）")
            .Build();

    internal static Modal BuildForumsModal(CustomId customId, GuildConfig config) =>
        new ModalBuilder()
            .WithTitle("编辑监控论坛白名单")
            .WithCustomId(customId.ToString())
            .AddSelectMenu(
                label: "监控论坛频道",
                customId: FieldMonitorForums,
                minValues: 0,
                maxValues: 25,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Forum, ChannelType.Media],
                defaultValues: ToChannelDefaults(config.MonitorForumChannelIds),
                description: "仅监控所选论坛下的帖子；清空即暂停本服务器监控")
            .Build();

    internal static Modal BuildChannelsModal(CustomId customId, GuildConfig config) =>
        new ModalBuilder()
            .WithTitle("编辑管理与输出频道")
            .WithCustomId(customId.ToString())
            .AddSelectMenu(
                label: "管理待审频道（必填）",
                customId: FieldChannelReview,
                minValues: 1,
                maxValues: 1,
                required: true,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News],
                defaultValues: ToChannelDefault(config.ReviewChannelId),
                description: "需要管理员按钮处理的审批卡片发到这里")
            .AddSelectMenu(
                label: "全量审计日志频道（可选）",
                customId: FieldChannelAuditLog,
                minValues: 0,
                maxValues: 1,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News],
                defaultValues: ToChannelDefault(config.AuditLogChannelId),
                description: "记录 AI 放行灰卡与全量留痕；留空即关闭（0）")
            .AddSelectMenu(
                label: "对外脱敏公示频道（可选）",
                customId: FieldChannelPublicity,
                minValues: 0,
                maxValues: 1,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News],
                defaultValues: ToChannelDefault(config.PublicityChannelId),
                description: "第 4 档及以上处罚公示发到这里；留空即关闭（0）")
            .AddSelectMenu(
                label: "/风控 命令频道收窄（可选）",
                customId: FieldChannelStaffCmd,
                minValues: 0,
                maxValues: 1,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News],
                defaultValues: ToChannelDefault(config.StaffCommandChannelId),
                description: "限定 /风控 与编辑配置在此频道使用；留空表示不限（0）")
            .AddSelectMenu(
                label: "申诉 / 联系管理频道（可选）",
                customId: FieldChannelAppeal,
                minValues: 0,
                maxValues: 1,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News],
                defaultValues: ToChannelDefault(config.AppealChannelId),
                description: "DM 提醒与处罚公示卡片附带异议申诉入口；留空即关闭（0）")
            .Build();

    internal static Modal BuildBaseThresholdsModal(CustomId customId, GuildConfig config)
    {
        var thresholds = config.Thresholds;
        return new ModalBuilder()
            .WithTitle("编辑基础与清零阈值")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "最低有效字数",
                customId: FieldMinSubstantiveChars,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.MinSubstantiveChars.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.MinSubstantiveCharsMin}–{ModerationThresholdLimits.MinSubstantiveCharsMax}（默认 5），不足视为低信息量")
            .AddTextInput(
                label: "连发合并窗口（分钟）",
                customId: FieldBurstMergeMinutes,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.BurstMergeMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.BurstMergeMinutesMin}–{ModerationThresholdLimits.BurstMergeMinutesMax}（默认 2），同贴连发合并计字")
            .AddTextInput(
                label: "他人回复豁免窗口（分钟）",
                customId: FieldOpReplyExempt,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 4,
                required: true,
                value: thresholds.OpOtherReplyExemptMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OpOtherReplyExemptMinutesMin}–{ModerationThresholdLimits.OpOtherReplyExemptMinutesMax}（默认 10），0 表示不豁免")
            .AddTextInput(
                label: "无违规清零天数",
                customId: FieldCleanResetDays,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.CleanResetDays.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.CleanResetDaysMin}–{ModerationThresholdLimits.CleanResetDaysMax}（默认 7），连续无新违规后清零")
            .AddTextInput(
                label: "审单超时自动关闭（分钟）",
                customId: FieldReviewTimeoutMinutes,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 5,
                required: true,
                value: config.ReviewTimeoutMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.ReviewTimeoutMinutesMin}–{ModerationThresholdLimits.ReviewTimeoutMinutesMax}（默认 {ModerationThresholdLimits.DefaultReviewTimeoutMinutes}=4小时，0 关闭，不续期）")
            .Build();
    }

    internal static Modal BuildNonOpThresholdsModal(CustomId customId, RuleThresholds thresholds) =>
        new ModalBuilder()
            .WithTitle("编辑非 OP 规则阈值")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "单帖每小时上限（次）",
                customId: FieldNonOpSinglePerHour,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.NonOpSingleThreadMaxPerHour.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMin}–{ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMax}（默认 2，按连发合并计次）")
            .AddTextInput(
                label: "单帖单日上限（次）",
                customId: FieldNonOpSinglePerDay,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.NonOpSingleThreadMaxPerDay.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMin}–{ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMax}（默认 12，按连发合并计次）")
            .AddTextInput(
                label: "跨贴扫版窗口（分钟）",
                customId: FieldCrossThreadWindow,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.CrossThreadWindowMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.CrossThreadWindowMinutesMin}–{ModerationThresholdLimits.CrossThreadWindowMinutesMax}（默认 10）")
            .AddTextInput(
                label: "跨贴扫版触发帖数",
                customId: FieldCrossThreadCount,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.CrossThreadMinThreads.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.CrossThreadMinThreadsMin}–{ModerationThresholdLimits.CrossThreadMinThreadsMax}（默认 16，即超过 15 贴）")
            .Build();

    internal static Modal BuildOpSingleThresholdsModal(CustomId customId, RuleThresholds thresholds) =>
        new ModalBuilder()
            .WithTitle("编辑 OP 新帖与老帖单帖阈值")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "新帖保护天数",
                customId: FieldNewThreadMaxAgeDays,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.NewThreadMaxAgeDays.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.NewThreadMaxAgeDaysMin}–{ModerationThresholdLimits.NewThreadMaxAgeDaysMax}（默认 30）")
            .AddTextInput(
                label: "新帖每小时上限",
                customId: FieldNewThreadMaxPerHour,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.NewThreadMaxPerHour.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.NewThreadMaxPerHourMin}–{ModerationThresholdLimits.NewThreadMaxPerHourMax}（默认 2）")
            .AddTextInput(
                label: "新帖单日上限",
                customId: FieldNewThreadMaxPerDay,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.NewThreadMaxPerDay.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.NewThreadMaxPerDayMin}–{ModerationThresholdLimits.NewThreadMaxPerDayMax}（默认 12）")
            .AddTextInput(
                label: "老帖立即触发间隔（分钟）",
                customId: FieldOldImmediateCooldown,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.OldThreadImmediateCooldownMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMin}–{ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMax}（默认 60）")
            .AddTextInput(
                label: "老帖容差冷却（分钟）",
                customId: FieldOldSoftCooldown,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 4,
                required: true,
                value: thresholds.OldThreadSoftCooldownMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OldThreadSoftCooldownMinutesMin}–{ModerationThresholdLimits.OldThreadSoftCooldownMinutesMax}（默认 110）")
            .Build();

    internal static Modal BuildOpRhythmThresholdsModal(CustomId customId, RuleThresholds thresholds) =>
        new ModalBuilder()
            .WithTitle("编辑老帖多作品 A/B 节奏")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "节奏 A 滑窗（分钟）",
                customId: FieldRhythmAWindow,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.OldMultiRhythmAWindowMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMin}–{ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMax}（默认 110）")
            .AddTextInput(
                label: "节奏 A 滑窗上限",
                customId: FieldRhythmAMax,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.OldMultiRhythmAMaxBumps.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMin}–{ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMax}（默认 5）")
            .AddTextInput(
                label: "节奏 B 滑窗（分钟）",
                customId: FieldRhythmBWindow,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 4,
                required: true,
                value: thresholds.OldMultiRhythmBWindowMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMin}–{ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMax}（默认 345）")
            .AddTextInput(
                label: "节奏 B 滑窗上限",
                customId: FieldRhythmBMax,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.OldMultiRhythmBMaxBumps.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMin}–{ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMax}（默认 15）")
            .Build();

    private static SelectMenuDefaultValue[] ToRoleDefaults(IEnumerable<ulong> ids) =>
        ids.Where(id => id != 0)
            .Distinct()
            .Take(SelectMenuBuilder.MaxValuesCount)
            .Select(id => new SelectMenuDefaultValue(id, SelectDefaultValueType.Role))
            .ToArray();

    private static SelectMenuDefaultValue[] ToChannelDefaults(IEnumerable<ulong> ids) =>
        ids.Where(id => id != 0)
            .Distinct()
            .Take(SelectMenuBuilder.MaxValuesCount)
            .Select(id => new SelectMenuDefaultValue(id, SelectDefaultValueType.Channel))
            .ToArray();

    private static SelectMenuDefaultValue[]? ToChannelDefault(ulong channelId) =>
        channelId == 0
            ? null
            : [new SelectMenuDefaultValue(channelId, SelectDefaultValueType.Channel)];

    private static bool TryParseInt(IModalInteractionData data, string customId, out int value)
    {
        value = 0;
        var raw = data.Components.FirstOrDefault(component => component.CustomId == customId)?.Value;
        return !string.IsNullOrWhiteSpace(raw)
               && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static List<ulong> ParseIds(IModalInteractionData data, string customId)
    {
        var values = data.Components.FirstOrDefault(component => component.CustomId == customId)?.Values;
        if (values is null)
        {
            return [];
        }

        var ids = new List<ulong>(values.Count);
        foreach (var value in values)
        {
            if (ulong.TryParse(value, out var id) && id != 0)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static bool TryParseRequiredChannelId(IModalInteractionData data, string customId, out ulong channelId)
    {
        channelId = 0;
        var value = data.Components.FirstOrDefault(component => component.CustomId == customId)?.Values?.FirstOrDefault();
        return ulong.TryParse(value, out channelId) && channelId != 0;
    }

    private static ulong ParseOptionalChannelId(IModalInteractionData data, string customId)
    {
        var value = data.Components.FirstOrDefault(component => component.CustomId == customId)?.Values?.FirstOrDefault();
        return ulong.TryParse(value, out var channelId) ? channelId : 0;
    }
}

/// <summary>
/// InteractionService 要求 <c>[ModalInteraction]</c> 方法的最后一个参数实现 <see cref="IModal"/>；
/// 实际字段值由 <see cref="ConfigEditorModule"/> 从 <c>modal.Data.Components</c> 解析。
/// </summary>
public sealed class ModerationConfigEditorModal : IModal
{
    public string Title => "风控配置编辑";
}
