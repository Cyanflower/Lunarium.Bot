using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Lunarium.Bot.AI;
using Lunarium.Bot.AI.Interaction;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;

namespace Lunarium.Bot.Moderation.Model;

/// <summary>
/// Moderation 机器人的完整配置（对应 <c>appsettings.json</c>）。
/// <para>
/// 公共节（<c>DeployerConfig</c> / <c>HealthConfig</c> / <c>RpcConfig</c> / <c>GuildConfigs</c>）继承自 <see cref="BotConfig{TGuildConfig}"/>，
/// AI 配置节来自 <see cref="AiConfig"/>；所有密钥仅从密钥文件、环境变量或运行期内存读取，不写入本配置文件。
/// </para>
/// </summary>
public sealed class ModerationConfig : BotConfig<GuildConfig>, IAiConfigHost
{
    /// <summary><see cref="RpcConfig.Remote"/> 中的 Archive 服务名称。</summary>
    public const string ArchiveRpcServiceName = "Archive";

    /// <summary>LLM 预审配置。</summary>
    public AiConfig AiConfig { get; set; } = new();

    public ModerationConfig()
    {
        RpcConfig = new RpcConfig
        {
            Remote = new Dictionary<string, RemoteRpcTargetConfig>(StringComparer.OrdinalIgnoreCase)
            {
                [ArchiveRpcServiceName] = new RemoteRpcTargetConfig
                {
                    Port = 52002,
                },
            },
        };
    }

    protected override IEnumerable<ValidationResult> ValidateAdditional(ValidationContext validationContext)
    {
        foreach (var result in ConfigValidation.Check(AiConfig, nameof(AiConfig)))
        {
            yield return result;
        }

        if (RpcConfig is not null && !RpcConfig.TryGetRemote(ArchiveRpcServiceName, out _))
        {
            yield return new ValidationResult(
                $"必须配置 Remote.{ArchiveRpcServiceName} 目标节点",
                [nameof(RpcConfig)]);
        }
    }
}

/// <summary>
/// 单个服务器的风控运行模式（支持通过 <c>/维护 编辑配置</c> 热切换）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ModerationMode>))]
public enum ModerationMode
{
    /// <summary>正常模式：规则检测、AI 预审、审计卡片推送与全部审单/手动处置均正常生效。</summary>
    Active = 0,

    /// <summary>仅观察模式：消息缓存、规则检测、AI 预审与审计卡片推送照常运行，但拦截全部写操作（审单按钮处置及 /风控 写命令），仅保留只读查证。</summary>
    ObserveOnly = 1,

    /// <summary>只读模式：仅静默维护 24h 消息滑窗缓存，关闭规则触发、幽灵顶帖检测与新审计卡片生成，同时拦截全部写操作，仅保留只读查证。</summary>
    ReadOnly = 2,
}

/// <summary><see cref="ModerationMode"/> 的行为判定与界面提示文案辅助方法。</summary>
public static class ModerationModeExtensions
{
    /// <summary>是否允许运行规则引擎、幽灵顶帖检测与 AI 预审出卡。</summary>
    public static bool AllowsDetection(this ModerationMode mode) =>
        mode is ModerationMode.Active or ModerationMode.ObserveOnly;

    /// <summary>是否允许执行写操作（审单按钮执行/忽略/捞回/重试/接管及 /风控 处罚/撤销/清零）。</summary>
    public static bool AllowsWriteActions(this ModerationMode mode) =>
        mode == ModerationMode.Active;

    /// <summary>用于配置面板与日志展示的简短中文标签。</summary>
    public static string GetDisplayLabel(this ModerationMode mode) => mode switch
    {
        ModerationMode.Active => "正常（Active）",
        ModerationMode.ObserveOnly => "仅观察（ObserveOnly）",
        ModerationMode.ReadOnly => "只读（ReadOnly）",
        _ => mode.ToString(),
    };

    /// <summary>用于交互写操作被拦截时的明确提示文案（注明未产生任何实际操作）。</summary>
    public static string GetBlockedActionMessage(this ModerationMode mode) => mode switch
    {
        ModerationMode.ObserveOnly =>
            "当前服务器处于「仅观察模式（ObserveOnly）」，本次操作已被拦截，未产生任何实际执行或状态变更（完整证据与 /风控 查询仍可正常使用）。",
        ModerationMode.ReadOnly =>
            "当前服务器处于「只读模式（ReadOnly）」，本次操作已被拦截，未产生任何实际执行或状态变更（完整证据与 /风控 查询仍可正常使用）。",
        _ =>
            "当前服务器处于受限运行模式，未产生任何实际操作。",
    };
}

/// <summary>AI 预审引擎模式（支持通过 <c>/维护 编辑配置</c> 热切换）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TriageMode>))]
public enum TriageMode
{
    /// <summary>单智能体多轮工具预审模式（旧版兼容回退选项）。</summary>
    Single = 0,

    /// <summary>MAGI 合议庭模式（KANT-1 / MILL-2 / ARISTOTLE-3 独立盲审与条件交锋 + SOLOMON-0 终审）。</summary>
    MagiCouncil = 1,
}

public sealed class GuildConfig : IValidatableObject
{
    /// <summary>当前服务器的风控运行模式（默认 <see cref="ModerationMode.Active"/>；支持通过 /维护 编辑配置 热切换）。</summary>
    public ModerationMode Mode { get; set; } = ModerationMode.Active;

    /// <summary>AI 预审引擎模式（默认 <see cref="TriageMode.MagiCouncil"/>；支持通过 /维护 编辑配置 热切换回单审）。</summary>
    public TriageMode TriageMode { get; set; } = TriageMode.MagiCouncil;

    /// <summary>前 3 次温和提醒档（第 1~3 档）且 AI 预审为 High 置信度 Escalate、非疑似脚本/反规避时，自动发送提醒并记账（需 Active 模式，默认关闭）。</summary>
    public bool AutoNotify { get; set; }

    /// <summary>待人工审批卡片超时自动关闭时长（分钟；默认 240=4 小时，不自动续期；0 表示关闭超时自动关单）。</summary>
    public int ReviewTimeoutMinutes { get; set; } = ModerationThresholdLimits.DefaultReviewTimeoutMinutes;

    /// <summary>监控的论坛频道 ID 白名单（仅监控这些论坛下的帖子）。</summary>
    public List<ulong> MonitorForumChannelIds { get; set; } = [];

    /// <summary>管理身份组 ID（可执行审单按钮与 /风控 命令，且自动豁免检测）。</summary>
    public List<ulong> StaffRoleIds { get; set; } = [];

    /// <summary>额外豁免检测的身份组 ID。</summary>
    public List<ulong> ExemptRoleIds { get; set; } = [];

    /// <summary>管理待审卡片频道（只收需要管理员按钮处理的案件）。</summary>
    [SnowflakeId]
    public ulong ReviewChannelId { get; set; }

    /// <summary>全量风控审计日志频道（可与 ReviewChannelId 相同，0 表示不单独发日志流）。</summary>
    public ulong AuditLogChannelId { get; set; }

    /// <summary>对外脱敏处罚公示频道（0 表示不发送公示）。</summary>
    public ulong PublicityChannelId { get; set; }

    /// <summary>异议申诉 / 联系管理频道（0 表示不附带频道跳转链接）。</summary>
    public ulong AppealChannelId { get; set; }

    /// <summary>/风控 斜杠命令所在管理频道（0 表示不限频道）。</summary>
    public ulong StaffCommandChannelId { get; set; }

    public RuleThresholds Thresholds { get; set; } = new();

    public GuildConfig GetDeepCopy() => new()
    {
        Mode = Mode,
        TriageMode = TriageMode,
        AutoNotify = AutoNotify,
        ReviewTimeoutMinutes = ReviewTimeoutMinutes,
        MonitorForumChannelIds = [.. MonitorForumChannelIds],
        StaffRoleIds = [.. StaffRoleIds],
        ExemptRoleIds = [.. ExemptRoleIds],
        ReviewChannelId = ReviewChannelId,
        AuditLogChannelId = AuditLogChannelId,
        PublicityChannelId = PublicityChannelId,
        AppealChannelId = AppealChannelId,
        StaffCommandChannelId = StaffCommandChannelId,
        Thresholds = Thresholds.GetDeepCopy(),
    };

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enum.IsDefined(Mode))
        {
            yield return new ValidationResult(
                $"必须是 Active / ObserveOnly / ReadOnly 之一，当前值为 '{Mode}'",
                [nameof(Mode)]);
        }

        if (!Enum.IsDefined(TriageMode))
        {
            yield return new ValidationResult(
                $"必须是 Single / MagiCouncil 之一，当前值为 '{TriageMode}'",
                [nameof(TriageMode)]);
        }

        if (!ModerationThresholdLimits.IsValidReviewTimeoutMinutes(ReviewTimeoutMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.ReviewTimeoutMinutesMin} 到 {ModerationThresholdLimits.ReviewTimeoutMinutesMax} 之间（0 表示关闭）",
                [nameof(ReviewTimeoutMinutes)]);
        }

        foreach (var result in ConfigValidation.CheckIdList(MonitorForumChannelIds, nameof(MonitorForumChannelIds)))
        {
            yield return result;
        }

        foreach (var result in ConfigValidation.CheckIdList(StaffRoleIds, nameof(StaffRoleIds)))
        {
            yield return result;
        }

        foreach (var result in ConfigValidation.CheckIdList(ExemptRoleIds, nameof(ExemptRoleIds)))
        {
            yield return result;
        }

        foreach (var result in ConfigValidation.Check(Thresholds, nameof(Thresholds)))
        {
            yield return result;
        }
    }
}

/// <summary>
/// 风控规则阈值的统一边界与校验方法（供 <see cref="RuleThresholds.Validate"/> 与交互配置面板共用，避免两处口径漂移）。
/// </summary>
public static class ModerationThresholdLimits
{
    public const int MinSubstantiveCharsMin = 1;
    public const int MinSubstantiveCharsMax = 100;

    public const int BurstMergeMinutesMin = 1;
    public const int BurstMergeMinutesMax = 30;

    public const int OpOtherReplyExemptMinutesMin = 0;
    public const int OpOtherReplyExemptMinutesMax = 1440;

    public const int CleanResetDaysMin = 1;
    public const int CleanResetDaysMax = 365;

    public const int NonOpSingleThreadMaxPerHourMin = 1;
    public const int NonOpSingleThreadMaxPerHourMax = 20;

    public const int NonOpSingleThreadMaxPerDayMin = 1;
    public const int NonOpSingleThreadMaxPerDayMax = 100;

    public const int CrossThreadWindowMinutesMin = 1;
    public const int CrossThreadWindowMinutesMax = 180;

    public const int CrossThreadMinThreadsMin = 2;
    public const int CrossThreadMinThreadsMax = 100;

    public const int NewThreadMaxAgeDaysMin = 1;
    public const int NewThreadMaxAgeDaysMax = 365;

    public const int NewThreadMaxPerHourMin = 1;
    public const int NewThreadMaxPerHourMax = 20;

    public const int NewThreadMaxPerDayMin = 1;
    public const int NewThreadMaxPerDayMax = 100;

    public const int OldThreadImmediateCooldownMinutesMin = 5;
    public const int OldThreadImmediateCooldownMinutesMax = 720;

    public const int OldThreadSoftCooldownMinutesMin = 10;
    public const int OldThreadSoftCooldownMinutesMax = 1440;

    public const int OldThreadSoftViolationMinCountMin = 1;
    public const int OldThreadSoftViolationMinCountMax = 20;

    public const int OldMultiRhythmAWindowMinutesMin = 10;
    public const int OldMultiRhythmAWindowMinutesMax = 720;

    public const int OldMultiRhythmAMaxBumpsMin = 1;
    public const int OldMultiRhythmAMaxBumpsMax = 50;

    public const int OldMultiRhythmBWindowMinutesMin = 30;
    public const int OldMultiRhythmBWindowMinutesMax = 1440;

    public const int OldMultiRhythmBMaxBumpsMin = 2;
    public const int OldMultiRhythmBMaxBumpsMax = 100;

    public const int ReviewTimeoutMinutesMin = 0;
    public const int ReviewTimeoutMinutesMax = 10080;
    public const int DefaultReviewTimeoutMinutes = 240;

    public static bool IsValidReviewTimeoutMinutes(int value) =>
        value is >= ReviewTimeoutMinutesMin and <= ReviewTimeoutMinutesMax;

    public static bool IsValidMinSubstantiveChars(int value) => value is >= MinSubstantiveCharsMin and <= MinSubstantiveCharsMax;
    public static bool IsValidBurstMergeMinutes(int value) => value is >= BurstMergeMinutesMin and <= BurstMergeMinutesMax;
    public static bool IsValidOpOtherReplyExemptMinutes(int value) => value is >= OpOtherReplyExemptMinutesMin and <= OpOtherReplyExemptMinutesMax;
    public static bool IsValidCleanResetDays(int value) => value is >= CleanResetDaysMin and <= CleanResetDaysMax;
    public static bool IsValidNonOpSingleThreadMaxPerHour(int value) => value is >= NonOpSingleThreadMaxPerHourMin and <= NonOpSingleThreadMaxPerHourMax;
    public static bool IsValidNonOpSingleThreadMaxPerDay(int value) => value is >= NonOpSingleThreadMaxPerDayMin and <= NonOpSingleThreadMaxPerDayMax;
    public static bool IsValidCrossThreadWindowMinutes(int value) => value is >= CrossThreadWindowMinutesMin and <= CrossThreadWindowMinutesMax;
    public static bool IsValidCrossThreadMinThreads(int value) => value is >= CrossThreadMinThreadsMin and <= CrossThreadMinThreadsMax;
    public static bool IsValidNewThreadMaxAgeDays(int value) => value is >= NewThreadMaxAgeDaysMin and <= NewThreadMaxAgeDaysMax;
    public static bool IsValidNewThreadMaxPerHour(int value) => value is >= NewThreadMaxPerHourMin and <= NewThreadMaxPerHourMax;
    public static bool IsValidNewThreadMaxPerDay(int value) => value is >= NewThreadMaxPerDayMin and <= NewThreadMaxPerDayMax;
    public static bool IsValidOldThreadImmediateCooldownMinutes(int value) => value is >= OldThreadImmediateCooldownMinutesMin and <= OldThreadImmediateCooldownMinutesMax;
    public static bool IsValidOldThreadSoftCooldownMinutes(int value) => value is >= OldThreadSoftCooldownMinutesMin and <= OldThreadSoftCooldownMinutesMax;
    public static bool IsValidOldThreadSoftViolationMinCount(int value) => value is >= OldThreadSoftViolationMinCountMin and <= OldThreadSoftViolationMinCountMax;
    public static bool IsValidOldMultiRhythmAWindowMinutes(int value) => value is >= OldMultiRhythmAWindowMinutesMin and <= OldMultiRhythmAWindowMinutesMax;
    public static bool IsValidOldMultiRhythmAMaxBumps(int value) => value is >= OldMultiRhythmAMaxBumpsMin and <= OldMultiRhythmAMaxBumpsMax;
    public static bool IsValidOldMultiRhythmBWindowMinutes(int value) => value is >= OldMultiRhythmBWindowMinutesMin and <= OldMultiRhythmBWindowMinutesMax;
    public static bool IsValidOldMultiRhythmBMaxBumps(int value) => value is >= OldMultiRhythmBMaxBumpsMin and <= OldMultiRhythmBMaxBumpsMax;
}

public sealed class RuleThresholds : IValidatableObject
{
    public int MinSubstantiveChars { get; set; } = 5;
    public int BurstMergeMinutes { get; set; } = 2;
    public int OpOtherReplyExemptMinutes { get; set; } = 10;
    public int CleanResetDays { get; set; } = 7;

    public int NonOpSingleThreadMaxPerHour { get; set; } = 2;
    public int NonOpSingleThreadMaxPerDay { get; set; } = 12;
    public int CrossThreadWindowMinutes { get; set; } = 10;
    public int CrossThreadMinThreads { get; set; } = 16;

    public int NewThreadMaxAgeDays { get; set; } = 30;
    public int NewThreadMaxPerHour { get; set; } = 2;
    public int NewThreadMaxPerDay { get; set; } = 12;

    public int OldThreadImmediateCooldownMinutes { get; set; } = 60;
    public int OldThreadSoftCooldownMinutes { get; set; } = 110;
    public int OldThreadSoftViolationMinCount { get; set; } = 2;

    public int OldMultiRhythmAWindowMinutes { get; set; } = 110;
    public int OldMultiRhythmAMaxBumps { get; set; } = 5;
    public int OldMultiRhythmBWindowMinutes { get; set; } = 345;
    public int OldMultiRhythmBMaxBumps { get; set; } = 15;

    public RuleThresholds GetDeepCopy() => new()
    {
        MinSubstantiveChars = MinSubstantiveChars,
        BurstMergeMinutes = BurstMergeMinutes,
        OpOtherReplyExemptMinutes = OpOtherReplyExemptMinutes,
        CleanResetDays = CleanResetDays,
        NonOpSingleThreadMaxPerHour = NonOpSingleThreadMaxPerHour,
        NonOpSingleThreadMaxPerDay = NonOpSingleThreadMaxPerDay,
        CrossThreadWindowMinutes = CrossThreadWindowMinutes,
        CrossThreadMinThreads = CrossThreadMinThreads,
        NewThreadMaxAgeDays = NewThreadMaxAgeDays,
        NewThreadMaxPerHour = NewThreadMaxPerHour,
        NewThreadMaxPerDay = NewThreadMaxPerDay,
        OldThreadImmediateCooldownMinutes = OldThreadImmediateCooldownMinutes,
        OldThreadSoftCooldownMinutes = OldThreadSoftCooldownMinutes,
        OldThreadSoftViolationMinCount = OldThreadSoftViolationMinCount,
        OldMultiRhythmAWindowMinutes = OldMultiRhythmAWindowMinutes,
        OldMultiRhythmAMaxBumps = OldMultiRhythmAMaxBumps,
        OldMultiRhythmBWindowMinutes = OldMultiRhythmBWindowMinutes,
        OldMultiRhythmBMaxBumps = OldMultiRhythmBMaxBumps,
    };

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!ModerationThresholdLimits.IsValidMinSubstantiveChars(MinSubstantiveChars))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.MinSubstantiveCharsMin} 到 {ModerationThresholdLimits.MinSubstantiveCharsMax} 之间",
                [nameof(MinSubstantiveChars)]);
        }

        if (!ModerationThresholdLimits.IsValidBurstMergeMinutes(BurstMergeMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.BurstMergeMinutesMin} 到 {ModerationThresholdLimits.BurstMergeMinutesMax} 之间",
                [nameof(BurstMergeMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidOpOtherReplyExemptMinutes(OpOtherReplyExemptMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OpOtherReplyExemptMinutesMin} 到 {ModerationThresholdLimits.OpOtherReplyExemptMinutesMax} 之间",
                [nameof(OpOtherReplyExemptMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidCleanResetDays(CleanResetDays))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.CleanResetDaysMin} 到 {ModerationThresholdLimits.CleanResetDaysMax} 之间",
                [nameof(CleanResetDays)]);
        }

        if (!ModerationThresholdLimits.IsValidNonOpSingleThreadMaxPerHour(NonOpSingleThreadMaxPerHour))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMin} 到 {ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMax} 之间",
                [nameof(NonOpSingleThreadMaxPerHour)]);
        }

        if (!ModerationThresholdLimits.IsValidNonOpSingleThreadMaxPerDay(NonOpSingleThreadMaxPerDay))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMin} 到 {ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMax} 之间",
                [nameof(NonOpSingleThreadMaxPerDay)]);
        }

        if (NonOpSingleThreadMaxPerHour > NonOpSingleThreadMaxPerDay)
        {
            yield return new ValidationResult(
                $"不能大于 {nameof(NonOpSingleThreadMaxPerDay)}（{NonOpSingleThreadMaxPerDay}）",
                [nameof(NonOpSingleThreadMaxPerHour)]);
        }

        if (!ModerationThresholdLimits.IsValidCrossThreadWindowMinutes(CrossThreadWindowMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.CrossThreadWindowMinutesMin} 到 {ModerationThresholdLimits.CrossThreadWindowMinutesMax} 之间",
                [nameof(CrossThreadWindowMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidCrossThreadMinThreads(CrossThreadMinThreads))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.CrossThreadMinThreadsMin} 到 {ModerationThresholdLimits.CrossThreadMinThreadsMax} 之间",
                [nameof(CrossThreadMinThreads)]);
        }

        if (!ModerationThresholdLimits.IsValidNewThreadMaxAgeDays(NewThreadMaxAgeDays))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.NewThreadMaxAgeDaysMin} 到 {ModerationThresholdLimits.NewThreadMaxAgeDaysMax} 之间",
                [nameof(NewThreadMaxAgeDays)]);
        }

        if (!ModerationThresholdLimits.IsValidNewThreadMaxPerHour(NewThreadMaxPerHour))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.NewThreadMaxPerHourMin} 到 {ModerationThresholdLimits.NewThreadMaxPerHourMax} 之间",
                [nameof(NewThreadMaxPerHour)]);
        }

        if (!ModerationThresholdLimits.IsValidNewThreadMaxPerDay(NewThreadMaxPerDay))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.NewThreadMaxPerDayMin} 到 {ModerationThresholdLimits.NewThreadMaxPerDayMax} 之间",
                [nameof(NewThreadMaxPerDay)]);
        }

        if (NewThreadMaxPerHour > NewThreadMaxPerDay)
        {
            yield return new ValidationResult(
                $"不能大于 {nameof(NewThreadMaxPerDay)}（{NewThreadMaxPerDay}）",
                [nameof(NewThreadMaxPerHour)]);
        }

        if (!ModerationThresholdLimits.IsValidOldThreadImmediateCooldownMinutes(OldThreadImmediateCooldownMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMin} 到 {ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMax} 之间",
                [nameof(OldThreadImmediateCooldownMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidOldThreadSoftCooldownMinutes(OldThreadSoftCooldownMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OldThreadSoftCooldownMinutesMin} 到 {ModerationThresholdLimits.OldThreadSoftCooldownMinutesMax} 之间",
                [nameof(OldThreadSoftCooldownMinutes)]);
        }

        if (OldThreadImmediateCooldownMinutes > OldThreadSoftCooldownMinutes)
        {
            yield return new ValidationResult(
                $"不能大于 {nameof(OldThreadSoftCooldownMinutes)}（{OldThreadSoftCooldownMinutes}）",
                [nameof(OldThreadImmediateCooldownMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidOldThreadSoftViolationMinCount(OldThreadSoftViolationMinCount))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OldThreadSoftViolationMinCountMin} 到 {ModerationThresholdLimits.OldThreadSoftViolationMinCountMax} 之间",
                [nameof(OldThreadSoftViolationMinCount)]);
        }

        if (!ModerationThresholdLimits.IsValidOldMultiRhythmAWindowMinutes(OldMultiRhythmAWindowMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMin} 到 {ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMax} 之间",
                [nameof(OldMultiRhythmAWindowMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidOldMultiRhythmAMaxBumps(OldMultiRhythmAMaxBumps))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMin} 到 {ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMax} 之间",
                [nameof(OldMultiRhythmAMaxBumps)]);
        }

        if (!ModerationThresholdLimits.IsValidOldMultiRhythmBWindowMinutes(OldMultiRhythmBWindowMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMin} 到 {ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMax} 之间",
                [nameof(OldMultiRhythmBWindowMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidOldMultiRhythmBMaxBumps(OldMultiRhythmBMaxBumps))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMin} 到 {ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMax} 之间",
                [nameof(OldMultiRhythmBMaxBumps)]);
        }

        if (OldMultiRhythmAWindowMinutes >= OldMultiRhythmBWindowMinutes)
        {
            yield return new ValidationResult(
                $"必须小于 {nameof(OldMultiRhythmBWindowMinutes)}（{OldMultiRhythmBWindowMinutes}）",
                [nameof(OldMultiRhythmAWindowMinutes)]);
        }

        if (OldMultiRhythmAMaxBumps >= OldMultiRhythmBMaxBumps)
        {
            yield return new ValidationResult(
                $"必须小于 {nameof(OldMultiRhythmBMaxBumps)}（{OldMultiRhythmBMaxBumps}）",
                [nameof(OldMultiRhythmAMaxBumps)]);
        }
    }
}
