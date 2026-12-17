using System.ComponentModel.DataAnnotations;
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

public sealed class GuildConfig : IValidatableObject
{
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

    /// <summary>/风控 斜杠命令所在管理频道（0 表示不限频道）。</summary>
    public ulong StaffCommandChannelId { get; set; }

    public RuleThresholds Thresholds { get; set; } = new();

    public GuildConfig GetDeepCopy() => new()
    {
        MonitorForumChannelIds = [.. MonitorForumChannelIds],
        StaffRoleIds = [.. StaffRoleIds],
        ExemptRoleIds = [.. ExemptRoleIds],
        ReviewChannelId = ReviewChannelId,
        AuditLogChannelId = AuditLogChannelId,
        PublicityChannelId = PublicityChannelId,
        StaffCommandChannelId = StaffCommandChannelId,
        Thresholds = Thresholds.GetDeepCopy(),
    };

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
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

    public const int NonOpRepeatWindowMinutesMin = 1;
    public const int NonOpRepeatWindowMinutesMax = 1440;

    public const int NonOpRepeatMinCountMin = 2;
    public const int NonOpRepeatMinCountMax = 50;

    public const int CrossThreadWindowMinutesMin = 1;
    public const int CrossThreadWindowMinutesMax = 180;

    public const int CrossThreadMinThreadsMin = 2;
    public const int CrossThreadMinThreadsMax = 50;

    public const int OpSelfBumpWindowHoursMin = 1;
    public const int OpSelfBumpWindowHoursMax = 168;

    public const int OpSelfBumpMinCountMin = 2;
    public const int OpSelfBumpMinCountMax = 50;

    public const int OpOtherReplyExemptMinutesMin = 0;
    public const int OpOtherReplyExemptMinutesMax = 1440;

    public const int GhostDeleteMaxAgeMinutesMin = 1;
    public const int GhostDeleteMaxAgeMinutesMax = 180;

    public const int GhostFollowupWaitMinutesMin = 1;
    public const int GhostFollowupWaitMinutesMax = 60;

    public const int GhostBumpWindowHoursMin = 1;
    public const int GhostBumpWindowHoursMax = 168;

    public const int GhostBumpMinCountMin = 1;
    public const int GhostBumpMinCountMax = 20;

    public const int CleanResetDaysMin = 1;
    public const int CleanResetDaysMax = 365;

    public static bool IsValidMinSubstantiveChars(int value) => value is >= MinSubstantiveCharsMin and <= MinSubstantiveCharsMax;
    public static bool IsValidBurstMergeMinutes(int value) => value is >= BurstMergeMinutesMin and <= BurstMergeMinutesMax;
    public static bool IsValidNonOpRepeatWindowMinutes(int value) => value is >= NonOpRepeatWindowMinutesMin and <= NonOpRepeatWindowMinutesMax;
    public static bool IsValidNonOpRepeatMinCount(int value) => value is >= NonOpRepeatMinCountMin and <= NonOpRepeatMinCountMax;
    public static bool IsValidCrossThreadWindowMinutes(int value) => value is >= CrossThreadWindowMinutesMin and <= CrossThreadWindowMinutesMax;
    public static bool IsValidCrossThreadMinThreads(int value) => value is >= CrossThreadMinThreadsMin and <= CrossThreadMinThreadsMax;
    public static bool IsValidOpSelfBumpWindowHours(int value) => value is >= OpSelfBumpWindowHoursMin and <= OpSelfBumpWindowHoursMax;
    public static bool IsValidOpSelfBumpMinCount(int value) => value is >= OpSelfBumpMinCountMin and <= OpSelfBumpMinCountMax;
    public static bool IsValidOpOtherReplyExemptMinutes(int value) => value is >= OpOtherReplyExemptMinutesMin and <= OpOtherReplyExemptMinutesMax;
    public static bool IsValidGhostDeleteMaxAgeMinutes(int value) => value is >= GhostDeleteMaxAgeMinutesMin and <= GhostDeleteMaxAgeMinutesMax;
    public static bool IsValidGhostFollowupWaitMinutes(int value) => value is >= GhostFollowupWaitMinutesMin and <= GhostFollowupWaitMinutesMax;
    public static bool IsValidGhostBumpWindowHours(int value) => value is >= GhostBumpWindowHoursMin and <= GhostBumpWindowHoursMax;
    public static bool IsValidGhostBumpMinCount(int value) => value is >= GhostBumpMinCountMin and <= GhostBumpMinCountMax;
    public static bool IsValidCleanResetDays(int value) => value is >= CleanResetDaysMin and <= CleanResetDaysMax;
}

public sealed class RuleThresholds : IValidatableObject
{
    public int MinSubstantiveChars { get; set; } = 5;
    public int BurstMergeMinutes { get; set; } = 2;
    public int NonOpRepeatWindowMinutes { get; set; } = 60;
    public int NonOpRepeatMinCount { get; set; } = 3;
    public int CrossThreadWindowMinutes { get; set; } = 10;
    public int CrossThreadMinThreads { get; set; } = 4;
    public int OpSelfBumpWindowHours { get; set; } = 24;
    public int OpSelfBumpMinCount { get; set; } = 5;
    public int OpOtherReplyExemptMinutes { get; set; } = 10;
    public int GhostDeleteMaxAgeMinutes { get; set; } = 30;
    public int GhostFollowupWaitMinutes { get; set; } = 10;
    public int GhostBumpWindowHours { get; set; } = 24;
    public int GhostBumpMinCount { get; set; } = 2;
    public int CleanResetDays { get; set; } = 7;

    public RuleThresholds GetDeepCopy() => new()
    {
        MinSubstantiveChars = MinSubstantiveChars,
        BurstMergeMinutes = BurstMergeMinutes,
        NonOpRepeatWindowMinutes = NonOpRepeatWindowMinutes,
        NonOpRepeatMinCount = NonOpRepeatMinCount,
        CrossThreadWindowMinutes = CrossThreadWindowMinutes,
        CrossThreadMinThreads = CrossThreadMinThreads,
        OpSelfBumpWindowHours = OpSelfBumpWindowHours,
        OpSelfBumpMinCount = OpSelfBumpMinCount,
        OpOtherReplyExemptMinutes = OpOtherReplyExemptMinutes,
        GhostDeleteMaxAgeMinutes = GhostDeleteMaxAgeMinutes,
        GhostFollowupWaitMinutes = GhostFollowupWaitMinutes,
        GhostBumpWindowHours = GhostBumpWindowHours,
        GhostBumpMinCount = GhostBumpMinCount,
        CleanResetDays = CleanResetDays,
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

        if (!ModerationThresholdLimits.IsValidNonOpRepeatWindowMinutes(NonOpRepeatWindowMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.NonOpRepeatWindowMinutesMin} 到 {ModerationThresholdLimits.NonOpRepeatWindowMinutesMax} 之间",
                [nameof(NonOpRepeatWindowMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidNonOpRepeatMinCount(NonOpRepeatMinCount))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.NonOpRepeatMinCountMin} 到 {ModerationThresholdLimits.NonOpRepeatMinCountMax} 之间",
                [nameof(NonOpRepeatMinCount)]);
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

        if (!ModerationThresholdLimits.IsValidOpSelfBumpWindowHours(OpSelfBumpWindowHours))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OpSelfBumpWindowHoursMin} 到 {ModerationThresholdLimits.OpSelfBumpWindowHoursMax} 之间",
                [nameof(OpSelfBumpWindowHours)]);
        }

        if (!ModerationThresholdLimits.IsValidOpSelfBumpMinCount(OpSelfBumpMinCount))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OpSelfBumpMinCountMin} 到 {ModerationThresholdLimits.OpSelfBumpMinCountMax} 之间",
                [nameof(OpSelfBumpMinCount)]);
        }

        if (!ModerationThresholdLimits.IsValidOpOtherReplyExemptMinutes(OpOtherReplyExemptMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.OpOtherReplyExemptMinutesMin} 到 {ModerationThresholdLimits.OpOtherReplyExemptMinutesMax} 之间",
                [nameof(OpOtherReplyExemptMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidGhostDeleteMaxAgeMinutes(GhostDeleteMaxAgeMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.GhostDeleteMaxAgeMinutesMin} 到 {ModerationThresholdLimits.GhostDeleteMaxAgeMinutesMax} 之间",
                [nameof(GhostDeleteMaxAgeMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidGhostFollowupWaitMinutes(GhostFollowupWaitMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.GhostFollowupWaitMinutesMin} 到 {ModerationThresholdLimits.GhostFollowupWaitMinutesMax} 之间",
                [nameof(GhostFollowupWaitMinutes)]);
        }

        if (!ModerationThresholdLimits.IsValidGhostBumpWindowHours(GhostBumpWindowHours))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.GhostBumpWindowHoursMin} 到 {ModerationThresholdLimits.GhostBumpWindowHoursMax} 之间",
                [nameof(GhostBumpWindowHours)]);
        }

        if (!ModerationThresholdLimits.IsValidGhostBumpMinCount(GhostBumpMinCount))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.GhostBumpMinCountMin} 到 {ModerationThresholdLimits.GhostBumpMinCountMax} 之间",
                [nameof(GhostBumpMinCount)]);
        }

        if (!ModerationThresholdLimits.IsValidCleanResetDays(CleanResetDays))
        {
            yield return new ValidationResult(
                $"必须在 {ModerationThresholdLimits.CleanResetDaysMin} 到 {ModerationThresholdLimits.CleanResetDaysMax} 之间",
                [nameof(CleanResetDays)]);
        }
    }
}
