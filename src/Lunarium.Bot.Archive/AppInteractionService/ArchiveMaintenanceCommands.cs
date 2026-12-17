using System.Globalization;

using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.InteractionSession;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Archive.Notifier;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.Archive.AppInteractionService;

/// <summary>归档配置面板与全局间隔设置。</summary>
[Group("维护", "归档维护配置命令")]
public sealed class ArchiveMaintenanceCommands : InteractionModuleBase<SocketInteractionContext>
{
    private const string EditConfigCommand = "编辑配置";
    private const string ResetIntervalCommand = "重设间隔";
    private const string ArchiveNowCommand = "立即归档";
    private const string PinnedStatusCommand = "置顶状态";

    private readonly ILogger _logger;
    private readonly ConfigLoader<ArchiveConfig> _configLoader;
    private readonly SessionManager _sessionManager;
    private readonly ArchiverManager _archiverManager;
    private readonly PinnedMonitoring _pinnedMonitoring;
    private readonly NotifierManager _notifierManager;

    public ArchiveMaintenanceCommands(
        ILogger logger,
        ConfigLoader<ArchiveConfig> configLoader,
        SessionManager sessionManager,
        ArchiverManager archiverManager,
        PinnedMonitoring pinnedMonitoring,
        NotifierManager notifierManager)
    {
        _logger = logger.ForContext("AppInteraction.ArchiveMaintenance");
        _configLoader = configLoader;
        _sessionManager = sessionManager;
        _archiverManager = archiverManager;
        _pinnedMonitoring = pinnedMonitoring;
        _notifierManager = notifierManager;
    }

    [SlashCommand(EditConfigCommand, "添加或修改 Bot 在本服务器的归档配置")]
    public async Task EditConfigAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync();

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"));
                return;
            }

            var isNew = !_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var existing);

            // 管理频道优先：频道仅管理组可见，先用它挡一道；
            // 新建配置只能由部署者/维护者发起，已有配置看 StaffRoleIds
            var failure = await ValidateStaffAsync(guild.Id);

            if (failure is not null)
            {
                track.Warning("{Command} 权限校验未通过: GuildId={GuildId}, UserId={UserId}",
                    EditConfigCommand, guild.Id, Context.User.Id);
                await FollowupAsync(components: failure);
                return;
            }

            var config = isNew ? new GuildConfig() : existing!.GetDeepCopy();
            var context = new ArchiveConfigEditorContext(
                config,
                guild,
                isNew,
                _configLoader.Value.IntervalMin);

            var session = _sessionManager.Register<ArchiveConfigEditorSession>(
                context,
                Context.User.Id.ToString());

            track.Info("{Command} 已创建配置编辑会话: GuildId={GuildId}, UserId={UserId}, IsNew={IsNew}, SessionId={SessionId}",
                EditConfigCommand, guild.Id, Context.User.Id, isNew, session.SessionId);

            await FollowupAsync(components: session.Render());
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 打开配置面板失败: GuildId={GuildId}, UserId={UserId}",
                EditConfigCommand, Context.Guild?.Id, Context.User.Id);
        }
    }

    [SlashCommand(ResetIntervalCommand, "重新设置全局归档间隔（分钟，默认 10）")]
    public async Task ResetIntervalAsync(
        [Summary("分钟", "新的归档间隔（5-1440），不填恢复默认 10")] int? minutes = null)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            var interval = minutes ?? ArchiveConfigLimits.DefaultIntervalMin;

            if (!_configLoader.Value.DeployerConfig.AllowModifyByInteraction)
            {
                await FollowupAsync(
                    components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改"),
                    ephemeral: true);
                return;
            }

            if (!ArchiveConfigLimits.IsValidInterval(interval))
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(
                        $"归档间隔必须在 {ArchiveConfigLimits.IntervalInclusiveMin}–{ArchiveConfigLimits.IntervalInclusiveMax} 分钟之间",
                        "### 输入无效"),
                    ephemeral: true);
                return;
            }

            var failure = await RuleEngine.ValidateAsync(
                Context,
                [.. StaffChannelGuard.RulesFor(_configLoader, Context.Guild?.Id ?? 0), new BaseRuleSet.RequireAdminUser(BuildBypassSet())]);

            if (failure is not null)
            {
                track.Warning("{Command} 权限校验未通过: UserId={UserId}", ResetIntervalCommand, Context.User.Id);
                await FollowupAsync(components: failure, ephemeral: true);
                return;
            }

            var errors = _configLoader.TryUpdate(root => root.IntervalMin = interval);
            if (errors.Count > 0)
            {
                track.Warning("{Command} 配置写回失败: UserId={UserId}, Errors={Errors}",
                    ResetIntervalCommand, Context.User.Id, string.Join(" | ", errors));

                await FollowupAsync(
                    components: MessagePrefab.FunctionFail(string.Join('\n', errors)),
                    ephemeral: true);
                return;
            }

            _archiverManager.UpdateInterval(interval);

            track.Info("{Command} 全局归档间隔已更新: UserId={UserId}, Interval={Interval}",
                ResetIntervalCommand, Context.User.Id, interval);

            await FollowupAsync(
                components: MessagePrefab.OperateSuccess($"全局归档间隔已设置为 {interval} 分钟"),
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 设置归档间隔失败: UserId={UserId}", ResetIntervalCommand, Context.User.Id);
            await FollowupAsync(
                components: MessagePrefab.FunctionFail("设置归档间隔时发生内部错误"),
                ephemeral: true);
        }
    }

    [SlashCommand(ArchiveNowCommand, "立即执行一轮归档（正在执行时会被跳过）")]
    public async Task ArchiveNowAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            var failure = await RuleEngine.ValidateAsync(
                Context,
                [.. StaffChannelGuard.RulesFor(_configLoader, Context.Guild?.Id ?? 0), new BaseRuleSet.RequireAdminUser(BuildBypassSet())]);

            if (failure is not null)
            {
                track.Warning("{Command} 权限校验未通过: UserId={UserId}", ArchiveNowCommand, Context.User.Id);
                await FollowupAsync(components: failure, ephemeral: true);
                return;
            }

            track.Info("{Command} 手动触发归档: GuildId={GuildId}, UserId={UserId}",
                ArchiveNowCommand, Context.Guild?.Id, Context.User.Id);

            var started = await _archiverManager.ManualArchive(CancellationToken.None);

            if (!started)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyNotifier("归档任务正在执行中，本次请求已跳过", "### 已跳过"),
                    ephemeral: true);
                return;
            }

            track.Info("{Command} 手动归档执行完成: GuildId={GuildId}, UserId={UserId}",
                ArchiveNowCommand, Context.Guild?.Id, Context.User.Id);

            await FollowupAsync(
                components: MessagePrefab.OperateSuccess("已完成一轮归档，结果见仪表盘频道报告"),
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 手动归档失败: GuildId={GuildId}, UserId={UserId}",
                ArchiveNowCommand, Context.Guild?.Id, Context.User.Id);

            await FollowupAsync(
                components: MessagePrefab.FunctionFail("手动归档时发生内部错误"),
                ephemeral: true);
        }
    }

    [SlashCommand(PinnedStatusCommand, "查看本服务器待处理的置顶告警")]
    public async Task PinnedStatusAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"), ephemeral: true);
                return;
            }

            // 只读查询：与配置面板同一套规则（管理频道 + 已有配置看 StaffRoleIds）
            var failure = await ValidateStaffAsync(guild.Id);

            if (failure is not null)
            {
                track.Warning("{Command} 权限校验未通过: GuildId={GuildId}, UserId={UserId}",
                    PinnedStatusCommand, guild.Id, Context.User.Id);
                await FollowupAsync(components: failure, ephemeral: true);
                return;
            }

            var alerts = _pinnedMonitoring.GetPendingAlerts(guild.Id);

            track.Info("{Command} 查询置顶告警: GuildId={GuildId}, UserId={UserId}, Count={Count}",
                PinnedStatusCommand, guild.Id, Context.User.Id, alerts.Count);

            await FollowupAsync(
                components: NotifierComponent.PinnedStatusList(guild.Name, alerts),
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 查询置顶告警失败: GuildId={GuildId}, UserId={UserId}",
                PinnedStatusCommand, Context.Guild?.Id, Context.User.Id);

            await FollowupAsync(
                components: MessagePrefab.FunctionFail("查询置顶告警时发生内部错误"),
                ephemeral: true);
        }
    }

    // 本模块带 [Group("维护")]，Discord.Net 默认会把组名拼进组件/模态命令路径，
    // 而查找时只用原始 customId → 必须 ignoreGroupNames 才能匹配。
    [ComponentInteraction("archive-editor:*:*", ignoreGroupNames: true)]
    public async Task EditorHandleAsync(string action, string sessionId)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (Context.Interaction is not SocketMessageComponent component)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是消息组件交互"), ephemeral: true);
                return;
            }

            if (!TryGetSession(track, action, sessionId, out var session, out var error))
            {
                await RespondAsync(components: MessagePrefab.AuthFail(error), ephemeral: true);
                return;
            }

            switch (action)
            {
                case "edit":
                    await RespondWithModalAsync(BuildEditModal(
                        new CustomId("archive-editor", action, session.SessionId),
                        session.Snapshot));
                    return;

                case "dashboard":
                    await RespondWithModalAsync(BuildDashboardModal(
                        new CustomId("archive-editor", action, session.SessionId),
                        session.Snapshot));
                    return;

                case "apply":
                    await ApplyAsync(track, component, session);
                    return;

                case "cancel":
                    session.Cancel();
                    _sessionManager.TryRemove(session.SessionId);
                    await component.UpdateAsync(message => message.Components = session.Render());
                    return;

                default:
                    track.Warning("{Action} 收到未注册的配置面板操作: UserId={UserId}, SessionId={SessionId}",
                        action, Context.User.Id, sessionId);
                    await RespondAsync(components: MessagePrefab.FunctionFail($"未注册的 Action: {action}"), ephemeral: true);
                    return;
            }
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理归档配置面板交互失败: Action={Action}, UserId={UserId}, SessionId={SessionId}",
                action, Context.User.Id, sessionId);
        }
    }

    [ModalInteraction("archive-editor:*:*", ignoreGroupNames: true)]
    public async Task EditorModalHandleAsync(string action, string sessionId, ArchiveConfigEditorModal modalShell)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (Context.Interaction is not SocketModal modal)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是模态窗交互"), ephemeral: true);
                return;
            }

            if (!string.Equals(action, "edit", StringComparison.Ordinal)
                && !string.Equals(action, "dashboard", StringComparison.Ordinal))
            {
                await RespondAsync(components: MessagePrefab.FunctionFail($"未注册的 Modal Action: {action}"), ephemeral: true);
                return;
            }

            if (!TryGetSession(track, action, sessionId, out var session, out var error))
            {
                await RespondAsync(components: MessagePrefab.AuthFail(error), ephemeral: true);
                return;
            }

            var data = modal.Data;

            if (string.Equals(action, "dashboard", StringComparison.Ordinal))
            {
                var dashboardChannel = ParseIds(data, "dashboardChannel").FirstOrDefault();
                session.SetDashboardChannel(dashboardChannel);

                track.Info("归档配置仪表盘频道已更新: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}, DashboardChannel={DashboardChannel}",
                    session.Context.Guild.Id, Context.User.Id, session.SessionId, dashboardChannel);

                await modal.UpdateAsync(message => message.Components = session.Render());
                return;
            }

            if (!TryParseInt(data, "archiveLimit", out var archiveLimit)
                || !ArchiveConfigLimits.IsValidLimit(archiveLimit))
            {
                await RespondAsync(
                    components: MessagePrefab.AnyFail(
                        $"活跃线程上限必须是 {ArchiveConfigLimits.LimitInclusiveMin}–{ArchiveConfigLimits.LimitExclusiveMax - 1} 之间的整数",
                        "### 输入无效"),
                    ephemeral: true);
                return;
            }

            var pinnedChannels = ParseIds(data, "pinnedChannels");
            var staffChannel = ParseIds(data, "staffChannel").FirstOrDefault();
            var auditLogChannel = ParseIds(data, "auditLogChannel").FirstOrDefault();
            var staffRoles = ParseIds(data, "staffRoles");

            if (pinnedChannels.Count > 0 && staffChannel == 0)
            {
                await RespondAsync(
                    components: MessagePrefab.AnyFail("配置了置顶监控频道时，必须选择管理频道", "### 输入无效"),
                    ephemeral: true);
                return;
            }

            session.SetArchiveLimit(archiveLimit);
            session.SetPinnedMonitoringChannels(pinnedChannels);
            session.SetStaffChannel(staffChannel);
            session.SetAuditLogChannel(auditLogChannel);
            session.SetStaffRoles(staffRoles);

            track.Info("归档配置模态窗已更新: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}, Limit={Limit}, PinnedCount={PinnedCount}, StaffChannel={StaffChannel}, AuditLogChannel={AuditLogChannel}, StaffCount={StaffCount}",
                session.Context.Guild.Id, Context.User.Id, session.SessionId,
                archiveLimit, pinnedChannels.Count, staffChannel, auditLogChannel, staffRoles.Count);

            await modal.UpdateAsync(message => message.Components = session.Render());
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理归档配置模态窗失败: Action={Action}, UserId={UserId}, SessionId={SessionId}",
                action, Context.User.Id, sessionId);
        }
    }

    private async Task ApplyAsync(TrackScope track, SocketMessageComponent component, ArchiveConfigEditorSession session)
    {
        if (!_configLoader.Value.DeployerConfig.AllowModifyByInteraction)
        {
            await RespondAsync(components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改"), ephemeral: true);
            return;
        }

        var guildId = session.Context.Guild.Id;

        // 二次鉴权：面板可能开很久（会话 1 小时且每次访问刷新），
        // 期间角色/配置可能已变，落盘前再校验一次。
        var failure = await ValidateStaffAsync(guildId);
        if (failure is not null)
        {
            track.Warning("归档配置二次鉴权未通过: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                guildId, Context.User.Id, session.SessionId);

            await RespondAsync(components: failure, ephemeral: true);
            return;
        }

        var oldConfig = _configLoader.Value.GuildConfigs.TryGetValue(guildId, out var existingConfig)
            ? existingConfig.GetDeepCopy()
            : null;
        var newConfig = session.BuildConfig();

        var errors = _configLoader.TryUpdate(root =>
        {
            root.GuildConfigs[guildId] = newConfig;
        });

        if (errors.Count > 0)
        {
            track.Warning("归档配置应用失败: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}, Errors={Errors}",
                guildId, Context.User.Id, session.SessionId, string.Join(" | ", errors));

            await RespondAsync(
                components: MessagePrefab.FunctionFail(string.Join('\n', errors)),
                ephemeral: true);
            return;
        }

        session.Complete();
        _sessionManager.TryRemove(session.SessionId);

        track.Info("归档配置应用成功: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
            guildId, Context.User.Id, session.SessionId);

        await SendConfigAuditCardAsync(track, guildId, Context.User.Id, oldConfig, newConfig);

        await component.UpdateAsync(message => message.Components = session.Render());
    }

    private async Task SendConfigAuditCardAsync(
        TrackScope track,
        ulong guildId,
        ulong actorId,
        GuildConfig? oldConfig,
        GuildConfig newConfig)
    {
        var changes = BuildConfigChanges(oldConfig, newConfig);
        if (changes.Count == 0)
        {
            return;
        }

        try
        {
            var message = await _notifierManager.ToAuditLogChannel(
                NotifierComponent.ArchiveConfigUpdated(guildId, actorId, created: oldConfig is null, changes),
                guildId,
                CancellationToken.None,
                AllowedMentions.None);

            if (message is null)
            {
                track.Warning("归档配置审计卡片未发送: GuildId={GuildId}, UserId={UserId}", guildId, actorId);
            }
        }
        catch (Exception ex)
        {
            track.Error(ex, "发送归档配置审计卡片失败: GuildId={GuildId}, UserId={UserId}", guildId, actorId);
        }
    }

    private static List<string> BuildConfigChanges(GuildConfig? oldConfig, GuildConfig newConfig)
    {
        var changes = new List<string>();

        if (oldConfig is null)
        {
            changes.Add($"活跃线程上限: {newConfig.ArchiveLimit}");
            changes.Add($"置顶监控频道: {FormatPinnedChannels(newConfig.PinnedMonitoringChannelIds)}");
            changes.Add($"管理频道: {FormatChannel(newConfig.StaffChannelId)}");
            changes.Add($"审计日志频道: {FormatChannel(newConfig.AuditLogChannelId)}");
            changes.Add($"仪表盘频道: {FormatDashboardChannel(newConfig.DashboardChannelId)}");
            changes.Add($"归档管理身份组: {FormatRoles(newConfig.StaffRoleIds)}");
            return changes;
        }

        if (oldConfig.ArchiveLimit != newConfig.ArchiveLimit)
        {
            changes.Add($"活跃线程上限: {oldConfig.ArchiveLimit} → {newConfig.ArchiveLimit}");
        }

        if (!oldConfig.PinnedMonitoringChannelIds.ToHashSet().SetEquals(newConfig.PinnedMonitoringChannelIds))
        {
            changes.Add($"置顶监控频道: {FormatPinnedChannels(oldConfig.PinnedMonitoringChannelIds)} → {FormatPinnedChannels(newConfig.PinnedMonitoringChannelIds)}");
        }

        if (oldConfig.StaffChannelId != newConfig.StaffChannelId)
        {
            changes.Add($"管理频道: {FormatChannel(oldConfig.StaffChannelId)} → {FormatChannel(newConfig.StaffChannelId)}");
        }

        if (oldConfig.AuditLogChannelId != newConfig.AuditLogChannelId)
        {
            changes.Add($"审计日志频道: {FormatChannel(oldConfig.AuditLogChannelId)} → {FormatChannel(newConfig.AuditLogChannelId)}");
        }

        if (oldConfig.DashboardChannelId != newConfig.DashboardChannelId)
        {
            changes.Add($"仪表盘频道: {FormatDashboardChannel(oldConfig.DashboardChannelId)} → {FormatDashboardChannel(newConfig.DashboardChannelId)}");
        }

        if (!oldConfig.StaffRoleIds.ToHashSet().SetEquals(newConfig.StaffRoleIds))
        {
            changes.Add($"归档管理身份组: {FormatRoles(oldConfig.StaffRoleIds)} → {FormatRoles(newConfig.StaffRoleIds)}");
        }

        return changes;
    }

    private static string FormatPinnedChannels(IReadOnlyCollection<ulong> ids)
        => ids.Count == 0 ? "全部父频道" : ids.JoinChannelMentions(", ");

    private static string FormatRoles(IReadOnlyCollection<ulong> ids)
        => ids.Count == 0 ? "未设置（仅部署者/维护者）" : ids.JoinRoleMentions(", ");

    private static string FormatChannel(ulong id)
        => id == 0 ? "未设置" : id.ToChannelMention();

    private static string FormatDashboardChannel(ulong id)
        => id == 0 ? "未设置（回退到 LogChannelId）" : id.ToChannelMention();

    private bool TryGetSession(
        TrackScope track,
        string action,
        string sessionId,
        out ArchiveConfigEditorSession session,
        out string error)
    {
        session = null!;
        error = string.Empty;

        var parsed = HasPrefixSessionId.TryParse(sessionId);
        if (parsed is null || !ulong.TryParse(parsed.Prefix, out var userId))
        {
            track.Error("{Action} 未能解析会话前缀: SessionId={SessionId}, UserId={UserId}",
                action, sessionId, Context.User.Id);
            error = "未能解析会话前缀";
            return false;
        }

        if (userId != Context.User.Id)
        {
            track.Warning("{Action} 非交互创建者不可操作: SessionId={SessionId}, UserId={UserId}, OwnerId={OwnerId}",
                action, sessionId, Context.User.Id, userId);
            error = "非交互创建者不可操作";
            return false;
        }

        if (!_sessionManager.TryGet<ArchiveConfigEditorSession>(sessionId, out var found) || found is null)
        {
            track.Warning("{Action} 配置会话不存在或已过期: SessionId={SessionId}, UserId={UserId}",
                action, sessionId, Context.User.Id);
            error = "交互已过期";
            return false;
        }

        // 面板/模态只允许在管理频道内操作（频道仅管理组可见）
        if (!StaffChannelGuard.IsInStaffChannel(_configLoader, found.Context.Guild.Id, Context.Channel.Id))
        {
            track.Warning("{Action} 不在管理频道内: SessionId={SessionId}, UserId={UserId}, GuildId={GuildId}, ChannelId={ChannelId}",
                action, sessionId, Context.User.Id, found.Context.Guild.Id, Context.Channel.Id);
            error = "该操作只能在管理频道内进行";
            return false;
        }

        session = found;
        return true;
    }

    private HashSet<ulong> BuildBypassSet() =>
        _configLoader.Value.DeployerConfig.GetMaintainerIds();

    /// <summary>
    /// 组件/模态回调的二次鉴权：管理频道 + 已有配置看角色，无配置时看部署者。
    /// 与斜杠命令的规则保持同一套语义。
    /// </summary>
    private async Task<MessageComponent?> ValidateStaffAsync(ulong guildId)
    {
        var channelRules = StaffChannelGuard.RulesFor(_configLoader, guildId);

        return _configLoader.Value.GuildConfigs.TryGetValue(guildId, out var guildConfig)
            ? await RuleEngine.ValidateAsync(
                Context,
                [.. channelRules, new BaseRuleSet.MaintainerBypass(BuildBypassSet()), new BaseRuleSet.RequireRole(guildConfig.StaffRoleIds.ToHashSet())])
            : await RuleEngine.ValidateAsync(
                Context,
                [.. channelRules, new BaseRuleSet.RequireAdminUser(BuildBypassSet())]);
    }

    private static Modal BuildEditModal(CustomId customId, GuildConfig config)
    {
        return new ModalBuilder()
            .WithTitle("编辑归档配置")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "活跃线程上限",
                customId: "archiveLimit",
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 3,
                required: true,
                value: config.ArchiveLimit.ToString(CultureInfo.InvariantCulture),
                description: $"{ArchiveConfigLimits.LimitInclusiveMin}–{ArchiveConfigLimits.LimitExclusiveMax - 1}")
            .AddSelectMenu(
                label: "置顶监控频道",
                customId: "pinnedChannels",
                minValues: 0,
                maxValues: 25,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News, ChannelType.Forum, ChannelType.Media],
                defaultValues: ToChannelDefaults(config.PinnedMonitoringChannelIds),
                description: "留空 = 全部父频道；选中的频道下的置顶帖会被监控和保护")
            .AddSelectMenu(
                label: "管理频道",
                customId: "staffChannel",
                minValues: 0,
                maxValues: 1,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News],
                defaultValues: ToChannelDefaults(config.StaffChannelId),
                description: "置顶告警发到这里；维护命令与按钮也限定在本频道；不选 = 告警静默")
            .AddSelectMenu(
                label: "审计日志频道",
                customId: "auditLogChannel",
                minValues: 0,
                maxValues: 1,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News],
                defaultValues: ToChannelDefaults(config.AuditLogChannelId),
                description: "优先归档/锁帖等审计卡片发到这里；不选 = 回退到管理频道")
            .AddSelectMenu(
                label: "归档管理身份组",
                customId: "staffRoles",
                minValues: 0,
                maxValues: 25,
                required: false,
                type: ComponentType.RoleSelect,
                defaultValues: ToRoleDefaults(config.StaffRoleIds),
                description: "可操作置顶告警与归档配置")
            .Build();
    }

    private static Modal BuildDashboardModal(CustomId customId, GuildConfig config)
    {
        return new ModalBuilder()
            .WithTitle("设置仪表盘频道")
            .WithCustomId(customId.ToString())
            .AddSelectMenu(
                label: "仪表盘频道",
                customId: "dashboardChannel",
                minValues: 0,
                maxValues: 1,
                required: false,
                type: ComponentType.ChannelSelect,
                channelTypes: [ChannelType.Text, ChannelType.News],
                defaultValues: ToChannelDefaults(config.DashboardChannelId),
                description: "定时归档执行报告发到这里；不选 = 回退到全局 LogChannelId")
            .Build();
    }

    private static SelectMenuDefaultValue[] ToRoleDefaults(IEnumerable<ulong> ids)
        => ids.Select(id => new SelectMenuDefaultValue(id, SelectDefaultValueType.Role)).ToArray();

    private static SelectMenuDefaultValue[] ToChannelDefaults(IEnumerable<ulong> ids)
        => ids.Select(id => new SelectMenuDefaultValue(id, SelectDefaultValueType.Channel)).ToArray();

    private static SelectMenuDefaultValue[]? ToChannelDefaults(ulong channelId)
        => channelId == 0
            ? null
            : [new SelectMenuDefaultValue(channelId, SelectDefaultValueType.Channel)];

    private static bool TryParseInt(IModalInteractionData data, string customId, out int value)
    {
        value = 0;
        var raw = data.Components.FirstOrDefault(component => component.CustomId == customId)?.Value;
        return int.TryParse(raw, out value);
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
}

/// <summary>InteractionService 要求 ModalInteraction 最后一个参数实现 IModal。</summary>
public sealed class ArchiveConfigEditorModal : IModal
{
    public string Title => "归档配置";
}
