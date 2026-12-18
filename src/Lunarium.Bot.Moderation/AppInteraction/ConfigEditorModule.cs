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

    internal const string FieldMinSubstantiveChars = "minChars";
    internal const string FieldBurstMergeMinutes = "burstMerge";
    internal const string FieldCleanResetDays = "cleanReset";
    internal const string FieldNonOpRepeatWindow = "nonOpRepeatWin";
    internal const string FieldNonOpRepeatCount = "nonOpRepeatCnt";
    internal const string FieldCrossThreadWindow = "crossWin";
    internal const string FieldCrossThreadCount = "crossCnt";
    internal const string FieldOpBumpWindow = "opBumpWin";
    internal const string FieldOpBumpCount = "opBumpCnt";
    internal const string FieldOpReplyExempt = "opReplyExempt";
    internal const string FieldGhostDeleteAge = "ghostDelAge";
    internal const string FieldGhostFollowupWait = "ghostWait";
    internal const string FieldGhostBumpWindow = "ghostWin";
    internal const string FieldGhostBumpCount = "ghostCnt";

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
                    await RespondWithModalAsync(BuildBaseThresholdsModal(customId, session.Snapshot.Thresholds));
                    return;

                case ModerationConfigEditorSession.ActionEditNonOp:
                    await RespondWithModalAsync(BuildNonOpThresholdsModal(customId, session.Snapshot.Thresholds));
                    return;

                case ModerationConfigEditorSession.ActionEditOpBump:
                    await RespondWithModalAsync(BuildOpSelfBumpThresholdsModal(customId, session.Snapshot.Thresholds));
                    return;

                case ModerationConfigEditorSession.ActionEditGhost:
                    await RespondWithModalAsync(BuildGhostBumpThresholdsModal(customId, session.Snapshot.Thresholds));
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
            "风控配置已应用: GuildId={GuildId}, UserId={UserId}, IsNew={IsNew}, SessionId={SessionId}, Mode={Mode}, ForumCount={ForumCount}, StaffRoleCount={StaffRoleCount}, ExemptRoleCount={ExemptRoleCount}, ReviewChannel={ReviewChannel}, AuditLogChannel={AuditLogChannel}, PublicityChannel={PublicityChannel}, StaffCommandChannel={StaffCommandChannel}",
            guildId, Context.User.Id, session.Context.IsNew, session.SessionId, applied.Mode,
            applied.MonitorForumChannelIds.Count, applied.StaffRoleIds.Count, applied.ExemptRoleIds.Count,
            applied.ReviewChannelId, applied.AuditLogChannelId, applied.PublicityChannelId, applied.StaffCommandChannelId);

        _audit.Info(
            "风控配置变更已落盘: GuildId={GuildId}, ActorId={ActorId}, IsNew={IsNew}, Mode={Mode}, ForumCount={ForumCount}, StaffRoleCount={StaffRoleCount}, ExemptRoleCount={ExemptRoleCount}, ReviewChannel={ReviewChannel}, AuditLogChannel={AuditLogChannel}, PublicityChannel={PublicityChannel}, StaffCommandChannel={StaffCommandChannel}",
            guildId, Context.User.Id, session.Context.IsNew, applied.Mode,
            applied.MonitorForumChannelIds.Count, applied.StaffRoleIds.Count, applied.ExemptRoleIds.Count,
            applied.ReviewChannelId, applied.AuditLogChannelId, applied.PublicityChannelId, applied.StaffCommandChannelId);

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

                session.SetChannels(reviewChannelId, auditLogChannelId, publicityChannelId, staffCommandChannelId);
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

                if (!TryParseInt(data, FieldCleanResetDays, out var cleanReset)
                    || !ModerationThresholdLimits.IsValidCleanResetDays(cleanReset))
                {
                    error = $"无违规清零天数必须是 {ModerationThresholdLimits.CleanResetDaysMin}–{ModerationThresholdLimits.CleanResetDaysMax} 之间的整数（天）";
                    return false;
                }

                session.SetBaseThresholds(minChars, burstMerge, cleanReset);
                return true;
            }

            case ModerationConfigEditorSession.ActionEditNonOp:
            {
                if (!TryParseInt(data, FieldNonOpRepeatWindow, out var repeatWin)
                    || !ModerationThresholdLimits.IsValidNonOpRepeatWindowMinutes(repeatWin))
                {
                    error = $"同贴重复窗口必须是 {ModerationThresholdLimits.NonOpRepeatWindowMinutesMin}–{ModerationThresholdLimits.NonOpRepeatWindowMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldNonOpRepeatCount, out var repeatCnt)
                    || !ModerationThresholdLimits.IsValidNonOpRepeatMinCount(repeatCnt))
                {
                    error = $"同贴重复触发条数必须是 {ModerationThresholdLimits.NonOpRepeatMinCountMin}–{ModerationThresholdLimits.NonOpRepeatMinCountMax} 之间的整数";
                    return false;
                }

                if (!TryParseInt(data, FieldCrossThreadWindow, out var crossWin)
                    || !ModerationThresholdLimits.IsValidCrossThreadWindowMinutes(crossWin))
                {
                    error = $"跨贴扫楼窗口必须是 {ModerationThresholdLimits.CrossThreadWindowMinutesMin}–{ModerationThresholdLimits.CrossThreadWindowMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldCrossThreadCount, out var crossCnt)
                    || !ModerationThresholdLimits.IsValidCrossThreadMinThreads(crossCnt))
                {
                    error = $"跨贴扫楼触发帖数必须是 {ModerationThresholdLimits.CrossThreadMinThreadsMin}–{ModerationThresholdLimits.CrossThreadMinThreadsMax} 之间的整数";
                    return false;
                }

                session.SetNonOpThresholds(repeatWin, repeatCnt, crossWin, crossCnt);
                return true;
            }

            case ModerationConfigEditorSession.ActionEditOpBump:
            {
                if (!TryParseInt(data, FieldOpBumpWindow, out var opWin)
                    || !ModerationThresholdLimits.IsValidOpSelfBumpWindowHours(opWin))
                {
                    error = $"OP 自顶统计窗口必须是 {ModerationThresholdLimits.OpSelfBumpWindowHoursMin}–{ModerationThresholdLimits.OpSelfBumpWindowHoursMax} 之间的整数（小时）";
                    return false;
                }

                if (!TryParseInt(data, FieldOpBumpCount, out var opCnt)
                    || !ModerationThresholdLimits.IsValidOpSelfBumpMinCount(opCnt))
                {
                    error = $"OP 自顶触发次数必须是 {ModerationThresholdLimits.OpSelfBumpMinCountMin}–{ModerationThresholdLimits.OpSelfBumpMinCountMax} 之间的整数";
                    return false;
                }

                if (!TryParseInt(data, FieldOpReplyExempt, out var opExempt)
                    || !ModerationThresholdLimits.IsValidOpOtherReplyExemptMinutes(opExempt))
                {
                    error = $"他人回复豁免窗口必须是 {ModerationThresholdLimits.OpOtherReplyExemptMinutesMin}–{ModerationThresholdLimits.OpOtherReplyExemptMinutesMax} 之间的整数（分钟，0 表示不豁免）";
                    return false;
                }

                session.SetOpSelfBumpThresholds(opWin, opCnt, opExempt);
                return true;
            }

            case ModerationConfigEditorSession.ActionEditGhost:
            {
                if (!TryParseInt(data, FieldGhostDeleteAge, out var delAge)
                    || !ModerationThresholdLimits.IsValidGhostDeleteMaxAgeMinutes(delAge))
                {
                    error = $"删帖判定最大存活时间必须是 {ModerationThresholdLimits.GhostDeleteMaxAgeMinutesMin}–{ModerationThresholdLimits.GhostDeleteMaxAgeMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldGhostFollowupWait, out var waitMin)
                    || !ModerationThresholdLimits.IsValidGhostFollowupWaitMinutes(waitMin))
                {
                    error = $"删后补发等待时间必须是 {ModerationThresholdLimits.GhostFollowupWaitMinutesMin}–{ModerationThresholdLimits.GhostFollowupWaitMinutesMax} 之间的整数（分钟）";
                    return false;
                }

                if (!TryParseInt(data, FieldGhostBumpWindow, out var ghostWin)
                    || !ModerationThresholdLimits.IsValidGhostBumpWindowHours(ghostWin))
                {
                    error = $"幽灵顶帖统计窗口必须是 {ModerationThresholdLimits.GhostBumpWindowHoursMin}–{ModerationThresholdLimits.GhostBumpWindowHoursMax} 之间的整数（小时）";
                    return false;
                }

                if (!TryParseInt(data, FieldGhostBumpCount, out var ghostCnt)
                    || !ModerationThresholdLimits.IsValidGhostBumpMinCount(ghostCnt))
                {
                    error = $"幽灵顶帖触发次数必须是 {ModerationThresholdLimits.GhostBumpMinCountMin}–{ModerationThresholdLimits.GhostBumpMinCountMax} 之间的整数";
                    return false;
                }

                session.SetGhostBumpThresholds(delAge, waitMin, ghostWin, ghostCnt);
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
                description: "第 2 档及以上处罚公示发到这里；留空即关闭（0）")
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
            .Build();

    internal static Modal BuildBaseThresholdsModal(CustomId customId, RuleThresholds thresholds) =>
        new ModalBuilder()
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
                label: "无违规清零天数",
                customId: FieldCleanResetDays,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.CleanResetDays.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.CleanResetDaysMin}–{ModerationThresholdLimits.CleanResetDaysMax}（默认 7），连续无新违规后清零")
            .Build();

    internal static Modal BuildNonOpThresholdsModal(CustomId customId, RuleThresholds thresholds) =>
        new ModalBuilder()
            .WithTitle("编辑非 OP 规则阈值")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "同贴重复窗口（分钟）",
                customId: FieldNonOpRepeatWindow,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 4,
                required: true,
                value: thresholds.NonOpRepeatWindowMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.NonOpRepeatWindowMinutesMin}–{ModerationThresholdLimits.NonOpRepeatWindowMinutesMax}（默认 60）")
            .AddTextInput(
                label: "同贴重复触发条数",
                customId: FieldNonOpRepeatCount,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.NonOpRepeatMinCount.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.NonOpRepeatMinCountMin}–{ModerationThresholdLimits.NonOpRepeatMinCountMax}（默认 3）")
            .AddTextInput(
                label: "跨贴扫楼窗口（分钟）",
                customId: FieldCrossThreadWindow,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.CrossThreadWindowMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.CrossThreadWindowMinutesMin}–{ModerationThresholdLimits.CrossThreadWindowMinutesMax}（默认 10）")
            .AddTextInput(
                label: "跨贴扫楼触发帖数",
                customId: FieldCrossThreadCount,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.CrossThreadMinThreads.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.CrossThreadMinThreadsMin}–{ModerationThresholdLimits.CrossThreadMinThreadsMax}（默认 4）")
            .Build();

    internal static Modal BuildOpSelfBumpThresholdsModal(CustomId customId, RuleThresholds thresholds) =>
        new ModalBuilder()
            .WithTitle("编辑 OP 自顶阈值")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "OP 自顶统计窗口（小时）",
                customId: FieldOpBumpWindow,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.OpSelfBumpWindowHours.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OpSelfBumpWindowHoursMin}–{ModerationThresholdLimits.OpSelfBumpWindowHoursMax}（默认 24）")
            .AddTextInput(
                label: "OP 自顶触发次数",
                customId: FieldOpBumpCount,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.OpSelfBumpMinCount.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OpSelfBumpMinCountMin}–{ModerationThresholdLimits.OpSelfBumpMinCountMax}（默认 5）")
            .AddTextInput(
                label: "他人回复豁免窗口（分钟）",
                customId: FieldOpReplyExempt,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 4,
                required: true,
                value: thresholds.OpOtherReplyExemptMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.OpOtherReplyExemptMinutesMin}–{ModerationThresholdLimits.OpOtherReplyExemptMinutesMax}（默认 10），0 表示不豁免")
            .Build();

    internal static Modal BuildGhostBumpThresholdsModal(CustomId customId, RuleThresholds thresholds) =>
        new ModalBuilder()
            .WithTitle("编辑幽灵顶帖阈值")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "删帖判定最大存活（分钟）",
                customId: FieldGhostDeleteAge,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.GhostDeleteMaxAgeMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.GhostDeleteMaxAgeMinutesMin}–{ModerationThresholdLimits.GhostDeleteMaxAgeMinutesMax}（默认 30）")
            .AddTextInput(
                label: "删后补发等待时间（分钟）",
                customId: FieldGhostFollowupWait,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.GhostFollowupWaitMinutes.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.GhostFollowupWaitMinutesMin}–{ModerationThresholdLimits.GhostFollowupWaitMinutesMax}（默认 10）")
            .AddTextInput(
                label: "幽灵顶帖统计窗口（小时）",
                customId: FieldGhostBumpWindow,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: thresholds.GhostBumpWindowHours.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.GhostBumpWindowHoursMin}–{ModerationThresholdLimits.GhostBumpWindowHoursMax}（默认 24）")
            .AddTextInput(
                label: "幽灵顶帖触发次数",
                customId: FieldGhostBumpCount,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: thresholds.GhostBumpMinCount.ToString(CultureInfo.InvariantCulture),
                description: $"{ModerationThresholdLimits.GhostBumpMinCountMin}–{ModerationThresholdLimits.GhostBumpMinCountMax}（默认 2）")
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
