using Discord;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.InteractionSession;

/// <summary>
/// 风控配置编辑器会话上下文（不耦合 <c>SocketGuild</c>，便于直接单元测试）。
/// </summary>
public sealed record ModerationConfigEditorContext(
    ulong GuildId,
    string GuildName,
    GuildConfig Config,
    bool IsNew,
    bool AllowModify) : ISessionContext<ModerationConfigEditorSession>
{
    public ModerationConfigEditorSession CreateSession(string cacheId, DateTimeOffset expiresAt) =>
        new(cacheId, expiresAt, this);
}

/// <summary>
/// 当前服务器风控配置（<c>GuildConfigs[guildId]</c>）的交互编辑会话。
/// <para>
/// 编辑期间仅操作独立深拷贝草稿；点击「应用」后才由交互模块走 <c>ConfigLoader.TryUpdate</c> 校验并原子落盘。
/// 当 <c>AllowModify == false</c> 时，可通过 <see cref="RenderReadOnlyPreview"/> 直接渲染只读面板而无需注册会话。
/// </para>
/// </summary>
public sealed class ModerationConfigEditorSession : BaseInteractionsSession<ModerationConfigEditorContext>
{
    /// <summary>自定义组件 ID 前缀（与审单按钮前缀 <c>mod</c> 隔离）。</summary>
    public const string ScopeName = "modcfg";

    public const string ActionSetModeActive = "modeActive";
    public const string ActionSetModeObserve = "modeObserve";
    public const string ActionSetModeReadOnly = "modeReadOnly";
    public const string ActionToggleAutoNotify = "toggleAutoNotify";
    public const string ActionToggleTriageMode = "toggleTriageMode";
    public const string ActionEditRoles = "editRoles";
    public const string ActionEditForums = "editForums";
    public const string ActionEditChannels = "editChannels";
    public const string ActionEditBase = "editBase";
    public const string ActionEditNonOp = "editNonOp";
    public const string ActionEditOpSingle = "editOpSingle";
    public const string ActionEditOpRhythm = "editOpRhythm";
    public const string ActionResetDefaults = "resetDefaults";
    public const string ActionApply = "apply";
    public const string ActionCancel = "cancel";

    private readonly object _sync = new();
    private readonly GuildConfig _guildConfig;
    private bool _isApplying;
    private bool _isCancel;
    private bool _isComplete;

    protected override string Scope => ScopeName;

    public ModerationConfigEditorSession(
        string sessionId,
        DateTimeOffset expiresAt,
        ModerationConfigEditorContext context)
        : base(sessionId, expiresAt, context)
    {
        _guildConfig = context.IsNew ? new GuildConfig() : context.Config.GetDeepCopy();
    }

    /// <summary>当前草稿实时视图，仅用于预填模态窗或读取只读状态。</summary>
    public GuildConfig Snapshot => _guildConfig;

    public bool IsCancelled
    {
        get
        {
            lock (_sync)
            {
                return _isCancel;
            }
        }
    }

    public bool IsCompleted
    {
        get
        {
            lock (_sync)
            {
                return _isComplete;
            }
        }
    }

    public bool IsFinished
    {
        get
        {
            lock (_sync)
            {
                return _isCancel || _isComplete;
            }
        }
    }

    /// <summary>无须注册会话，直接渲染当前服务器的只读配置预览卡片。</summary>
    public static MessageComponent RenderReadOnlyPreview(
        ulong guildId,
        string guildName,
        GuildConfig config,
        bool isNew)
    {
        ArgumentNullException.ThrowIfNull(config);

        var context = new ModerationConfigEditorContext(guildId, guildName, config, isNew, AllowModify: false);
        var draft = isNew ? new GuildConfig() : config.GetDeepCopy();
        return RenderCore(context, draft, customIdFactory: null, isCancel: false, isComplete: false);
    }

    public override MessageComponent Render()
    {
        lock (_sync)
        {
            return RenderCore(Context, _guildConfig.GetDeepCopy(), CustomId, _isCancel, _isComplete);
        }
    }

    public GuildConfig BuildConfig()
    {
        lock (_sync)
        {
            return _guildConfig.GetDeepCopy();
        }
    }

    /// <summary>尝试抢占「应用」执行权，防止并发双击「应用」或与「取消」竞态。</summary>
    public bool TryBeginApply()
    {
        lock (_sync)
        {
            if (_isApplying || _isCancel || _isComplete)
            {
                return false;
            }

            _isApplying = true;
            return true;
        }
    }

    /// <summary>结束一次「应用」尝试；成功时进入终态，失败时释放锁允许用户修正后重试。</summary>
    public void EndApply(bool succeeded)
    {
        lock (_sync)
        {
            _isApplying = false;
            if (succeeded)
            {
                _isComplete = true;
            }
        }
    }

    /// <summary>尝试进入已取消终态；若正在应用或已终结则返回 <see langword="false"/>。</summary>
    public bool TryCancel()
    {
        lock (_sync)
        {
            if (_isApplying || _isCancel || _isComplete)
            {
                return false;
            }

            _isCancel = true;
            return true;
        }
    }

    public void Complete()
    {
        lock (_sync)
        {
            _isApplying = false;
            _isComplete = true;
        }
    }

    public void Cancel()
    {
        lock (_sync)
        {
            _isApplying = false;
            _isCancel = true;
        }
    }

    public void SetMode(ModerationMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "不支持的风控运行模式");
        }

        lock (_sync)
        {
            _guildConfig.Mode = mode;
        }
    }

    public void ToggleAutoNotify()
    {
        lock (_sync)
        {
            _guildConfig.AutoNotify = !_guildConfig.AutoNotify;
        }
    }

    public void ToggleTriageMode()
    {
        lock (_sync)
        {
            _guildConfig.TriageMode = _guildConfig.TriageMode == TriageMode.MagiCouncil
                ? TriageMode.Single
                : TriageMode.MagiCouncil;
        }
    }

    public void SetRoles(IReadOnlyList<ulong> staffRoleIds, IReadOnlyList<ulong> exemptRoleIds)
    {
        ArgumentNullException.ThrowIfNull(staffRoleIds);
        ArgumentNullException.ThrowIfNull(exemptRoleIds);

        lock (_sync)
        {
            _guildConfig.StaffRoleIds = NormalizeIds(staffRoleIds);
            _guildConfig.ExemptRoleIds = NormalizeIds(exemptRoleIds);
        }
    }

    public void SetMonitorForumChannelIds(IReadOnlyList<ulong> forumChannelIds)
    {
        ArgumentNullException.ThrowIfNull(forumChannelIds);

        lock (_sync)
        {
            _guildConfig.MonitorForumChannelIds = NormalizeIds(forumChannelIds);
        }
    }

    public void SetChannels(
        ulong reviewChannelId,
        ulong auditLogChannelId,
        ulong publicityChannelId,
        ulong staffCommandChannelId,
        ulong appealChannelId = 0)
    {
        lock (_sync)
        {
            _guildConfig.ReviewChannelId = reviewChannelId;
            _guildConfig.AuditLogChannelId = auditLogChannelId;
            _guildConfig.PublicityChannelId = publicityChannelId;
            _guildConfig.StaffCommandChannelId = staffCommandChannelId;
            _guildConfig.AppealChannelId = appealChannelId;
        }
    }

    public void SetBaseThresholds(
        int minSubstantiveChars,
        int burstMergeMinutes,
        int opOtherReplyExemptMinutes,
        int cleanResetDays,
        int? reviewTimeoutMinutes = null)
    {
        lock (_sync)
        {
            _guildConfig.Thresholds.MinSubstantiveChars = minSubstantiveChars;
            _guildConfig.Thresholds.BurstMergeMinutes = burstMergeMinutes;
            _guildConfig.Thresholds.OpOtherReplyExemptMinutes = opOtherReplyExemptMinutes;
            _guildConfig.Thresholds.CleanResetDays = cleanResetDays;
            if (reviewTimeoutMinutes is { } timeout)
            {
                _guildConfig.ReviewTimeoutMinutes = timeout;
            }
        }
    }

    public void SetNonOpThresholds(
        int singleThreadMaxPerHour,
        int singleThreadMaxPerDay,
        int crossThreadWindowMinutes,
        int crossThreadMinThreads)
    {
        lock (_sync)
        {
            _guildConfig.Thresholds.NonOpSingleThreadMaxPerHour = singleThreadMaxPerHour;
            _guildConfig.Thresholds.NonOpSingleThreadMaxPerDay = singleThreadMaxPerDay;
            _guildConfig.Thresholds.CrossThreadWindowMinutes = crossThreadWindowMinutes;
            _guildConfig.Thresholds.CrossThreadMinThreads = crossThreadMinThreads;
        }
    }

    public void SetOpSingleThresholds(
        int newThreadMaxAgeDays,
        int newThreadMaxPerHour,
        int newThreadMaxPerDay,
        int oldThreadImmediateCooldownMinutes,
        int oldThreadSoftCooldownMinutes)
    {
        lock (_sync)
        {
            _guildConfig.Thresholds.NewThreadMaxAgeDays = newThreadMaxAgeDays;
            _guildConfig.Thresholds.NewThreadMaxPerHour = newThreadMaxPerHour;
            _guildConfig.Thresholds.NewThreadMaxPerDay = newThreadMaxPerDay;
            _guildConfig.Thresholds.OldThreadImmediateCooldownMinutes = oldThreadImmediateCooldownMinutes;
            _guildConfig.Thresholds.OldThreadSoftCooldownMinutes = oldThreadSoftCooldownMinutes;
        }
    }

    public void SetOpRhythmThresholds(
        int rhythmAWindowMinutes,
        int rhythmAMaxBumps,
        int rhythmBWindowMinutes,
        int rhythmBMaxBumps)
    {
        lock (_sync)
        {
            _guildConfig.Thresholds.OldMultiRhythmAWindowMinutes = rhythmAWindowMinutes;
            _guildConfig.Thresholds.OldMultiRhythmAMaxBumps = rhythmAMaxBumps;
            _guildConfig.Thresholds.OldMultiRhythmBWindowMinutes = rhythmBWindowMinutes;
            _guildConfig.Thresholds.OldMultiRhythmBMaxBumps = rhythmBMaxBumps;
        }
    }

    public void ResetThresholdsToDefault()
    {
        lock (_sync)
        {
            _guildConfig.Thresholds = new RuleThresholds();
        }
    }

    private static MessageComponent RenderCore(
        ModerationConfigEditorContext context,
        GuildConfig config,
        Func<string, string>? customIdFactory,
        bool isCancel,
        bool isComplete)
    {
        var interactive = context.AllowModify && customIdFactory is not null;
        var disabled = !interactive || isCancel || isComplete;
        var thresholds = config.Thresholds;

        var accentColor = isComplete
            ? Color.DarkGreen
            : isCancel
                ? Color.LightGrey
                : !context.AllowModify
                    ? Color.Gold
                    : Color.Blue;

        var title = !context.AllowModify
            ? (context.IsNew ? "## 风控配置预览（未配置）" : "## 风控配置预览（只读）")
            : (context.IsNew ? "## 风控配置新建" : "## 风控配置编辑");

        var component = new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(accentColor);
            container.WithTextDisplay($"""
                {title}
                - 服务器: {context.GuildName} (`{context.GuildId}`)
                - 运行模式: {FormatMode(config.Mode)}
                - AI 预审模式: {FormatTriageMode(config.TriageMode)}
                - 自动提醒（前 3 次）: {(config.AutoNotify ? (config.TriageMode == TriageMode.MagiCouncil ? "已开启（需 Active + 3:0全票 + AI High/Medium + 非脚本）" : "已开启（需 Active + AI High + 非脚本）") : "已关闭")}
                - 待审超时自动关闭: {(config.ReviewTimeoutMinutes > 0 ? $"{PunishmentTierTable.FormatMinutes(config.ReviewTimeoutMinutes)}（{config.ReviewTimeoutMinutes} 分钟，不自动续期）" : "已关闭（0）")}
                """);
            if (interactive)
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "正常",
                        customId: customIdFactory!(ActionSetModeActive),
                        style: config.Mode == ModerationMode.Active ? ButtonStyle.Primary : ButtonStyle.Secondary,
                        emote: new Emoji("🟢"),
                        disabled: disabled || config.Mode == ModerationMode.Active);
                    row.WithButton(
                        label: "仅观察",
                        customId: customIdFactory!(ActionSetModeObserve),
                        style: config.Mode == ModerationMode.ObserveOnly ? ButtonStyle.Primary : ButtonStyle.Secondary,
                        emote: new Emoji("🟡"),
                        disabled: disabled || config.Mode == ModerationMode.ObserveOnly);
                    row.WithButton(
                        label: "只读",
                        customId: customIdFactory!(ActionSetModeReadOnly),
                        style: config.Mode == ModerationMode.ReadOnly ? ButtonStyle.Primary : ButtonStyle.Secondary,
                        emote: new Emoji("🔒"),
                        disabled: disabled || config.Mode == ModerationMode.ReadOnly);
                    row.WithButton(
                        label: config.AutoNotify ? "自动提醒：开" : "自动提醒：关",
                        customId: customIdFactory!(ActionToggleAutoNotify),
                        style: config.AutoNotify ? ButtonStyle.Success : ButtonStyle.Secondary,
                        emote: new Emoji(config.AutoNotify ? "⚡" : "🔕"),
                        disabled: disabled);
                    row.WithButton(
                        label: config.TriageMode == TriageMode.MagiCouncil ? "AI：MAGI合议" : "AI：单审",
                        customId: customIdFactory!(ActionToggleTriageMode),
                        style: config.TriageMode == TriageMode.MagiCouncil ? ButtonStyle.Primary : ButtonStyle.Secondary,
                        emote: new Emoji(config.TriageMode == TriageMode.MagiCouncil ? "⚖️" : "🤖"),
                        disabled: disabled);
                });
            }

            // ==== 身份组 ====
            container.WithSeparator();
            container.WithTextDisplay($"""
                ### 身份组
                - 管理身份组: {FormatRoleList(config.StaffRoleIds, "未设置（仅维护者可操作）")}
                - 额外豁免身份组: {FormatRoleList(config.ExemptRoleIds, "无")}
                """);
            if (interactive)
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "编辑身份组",
                        customId: customIdFactory!(ActionEditRoles),
                        style: ButtonStyle.Primary,
                        emote: new Emoji("👥"),
                        disabled: disabled);
                });
            }

            // ==== 频道 ====
            container.WithSeparator();
            container.WithTextDisplay($"""
                ### 频道
                - 监控论坛白名单: {FormatChannelList(config.MonitorForumChannelIds, "未设置（暂停监控）")}
                - 管理待审频道（必填）: {FormatChannel(config.ReviewChannelId, "⚠️ 未设置（应用前必填）")}
                - 全量审计日志频道: {FormatChannel(config.AuditLogChannelId, "已关闭（0）")}
                - 对外脱敏公示频道: {FormatChannel(config.PublicityChannelId, "已关闭（0）")}
                - 异议申诉 / 联系管理频道: {FormatChannel(config.AppealChannelId, "已关闭（0）")}
                - `/风控` 命令频道收窄: {FormatChannel(config.StaffCommandChannelId, "不限频道（0）")}
                """);
            if (interactive)
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "监控论坛",
                        customId: customIdFactory!(ActionEditForums),
                        style: ButtonStyle.Primary,
                        emote: new Emoji("🗂️"),
                        disabled: disabled);
                    row.WithButton(
                        label: "管理与输出频道",
                        customId: customIdFactory!(ActionEditChannels),
                        style: ButtonStyle.Primary,
                        emote: new Emoji("📢"),
                        disabled: disabled);
                });
            }

            // ==== 规则阈值 ====
            container.WithSeparator();
            container.WithTextDisplay($"""
                ### 规则阈值
                - 基础与豁免: 有效字数 ≥ **{thresholds.MinSubstantiveChars}** 字 · 连发合并 **{thresholds.BurstMergeMinutes}** 分钟 · 他人回复豁免 **{thresholds.OpOtherReplyExemptMinutes}** 分钟 · 清零 **{thresholds.CleanResetDays}** 天
                - 非 OP 规则: 单帖超频（1h ≤ **{thresholds.NonOpSingleThreadMaxPerHour}** 次 / 24h ≤ **{thresholds.NonOpSingleThreadMaxPerDay}** 次）· 跨贴扫版 **{thresholds.CrossThreadWindowMinutes}** 分钟内 ≥ **{thresholds.CrossThreadMinThreads}** 帖
                - OP 单帖: ≤ **{thresholds.NewThreadMaxAgeDays}** 天新帖（1h ≤ **{thresholds.NewThreadMaxPerHour}** 次 / 24h ≤ **{thresholds.NewThreadMaxPerDay}** 次）· 老帖冷却（&lt; **{thresholds.OldThreadImmediateCooldownMinutes}** 分钟即触发 / &lt; **{thresholds.OldThreadSoftCooldownMinutes}** 分钟累计 ≥ **{thresholds.OldThreadSoftViolationMinCount}** 次）
                - 老帖 A/B 节奏: A 窗 **{thresholds.OldMultiRhythmAWindowMinutes}** 分钟 ≤ **{thresholds.OldMultiRhythmAMaxBumps}** 次 · B 窗 **{thresholds.OldMultiRhythmBWindowMinutes}** 分钟 ≤ **{thresholds.OldMultiRhythmBMaxBumps}** 次
                """);
            if (interactive)
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "基础与清零",
                        customId: customIdFactory!(ActionEditBase),
                        style: ButtonStyle.Secondary,
                        disabled: disabled);
                    row.WithButton(
                        label: "非 OP 规则",
                        customId: customIdFactory!(ActionEditNonOp),
                        style: ButtonStyle.Secondary,
                        disabled: disabled);
                    row.WithButton(
                        label: "OP 单帖",
                        customId: customIdFactory!(ActionEditOpSingle),
                        style: ButtonStyle.Secondary,
                        disabled: disabled);
                    row.WithButton(
                        label: "老帖 A/B",
                        customId: customIdFactory!(ActionEditOpRhythm),
                        style: ButtonStyle.Secondary,
                        disabled: disabled);
                    row.WithButton(
                        label: "恢复默认",
                        customId: customIdFactory!(ActionResetDefaults),
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("↩️"),
                        disabled: disabled);
                });
            }

            // ==== 底部状态 / 操作 ====
            container.WithSeparator();
            if (!context.AllowModify)
            {
                var readOnlyNote = context.IsNew
                    ? "-# 只读预览模式：本服务器尚未配置且当前未开启交互修改（`DeployerConfig.AllowModifyByInteraction = false`），请手工编辑 `appsettings.json`。"
                    : "-# 只读预览模式：当前未开启交互修改（`DeployerConfig.AllowModifyByInteraction = false`），请手工编辑 `appsettings.json`。";
                container.WithTextDisplay(readOnlyNote);
            }
            else if (isCancel)
            {
                container.WithTextDisplay("-# 配置编辑已取消（未写入磁盘）。");
            }
            else if (isComplete)
            {
                container.WithTextDisplay("-# 配置已应用并即时热生效。");
            }
            else
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "应用",
                        customId: customIdFactory!(ActionApply),
                        style: ButtonStyle.Success,
                        emote: new Emoji("✅"),
                        disabled: disabled);
                    row.WithButton(
                        label: "取消",
                        customId: customIdFactory!(ActionCancel),
                        style: ButtonStyle.Danger,
                        emote: new Emoji("✖️"),
                        disabled: disabled);
                });
            }
        });

        // 交互态总组件数 29（Discord Component V2 上限 40），为后续字段留出充足余量。
        return component.Build();
    }

    private static string FormatTriageMode(TriageMode mode) => mode switch
    {
        TriageMode.MagiCouncil => "⚖️ MAGI 合议庭（`MagiCouncil`）— 3 角色盲审与条件交锋 + SOLOMON-0 终审",
        TriageMode.Single => "🤖 单审（`Single`）— 单智能体多轮工具预审",
        _ => mode.ToString(),
    };

    private static string FormatMode(ModerationMode mode) => mode switch
    {
        ModerationMode.Active => "🟢 正常（`Active`）— 规则检测、AI 预审与审单执行均正常生效",
        ModerationMode.ObserveOnly => "🟡 仅观察（`ObserveOnly`）— 规则与 AI 照常触发出卡，拦截全部执行/写操作",
        ModerationMode.ReadOnly => "🔒 只读（`ReadOnly`）— 仅静默缓存消息，不触发新卡片，拦截全部写操作",
        _ => mode.ToString(),
    };

    private static List<ulong> NormalizeIds(IReadOnlyList<ulong> ids) =>
        ids.Where(id => id != 0).Distinct().ToList();

    private static string FormatRoleList(IReadOnlyCollection<ulong> ids, string emptyFallback) =>
        ids.Count == 0 ? emptyFallback : ids.JoinRoleMentions(" ");

    private static string FormatChannelList(IReadOnlyCollection<ulong> ids, string emptyFallback) =>
        ids.Count == 0 ? emptyFallback : ids.JoinChannelMentions(" ");

    private static string FormatChannel(ulong id, string emptyFallback) =>
        id == 0 ? emptyFallback : id.ToChannelMention();
}
