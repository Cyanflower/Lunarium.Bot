using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.AI;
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
public sealed class ModerationConfig : BotConfig<GuildConfig>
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
        if (MinSubstantiveChars is < 1 or > 100)
        {
            yield return new ValidationResult("必须在 1 到 100 之间", [nameof(MinSubstantiveChars)]);
        }

        if (BurstMergeMinutes is < 1 or > 30)
        {
            yield return new ValidationResult("必须在 1 到 30 之间", [nameof(BurstMergeMinutes)]);
        }

        if (NonOpRepeatWindowMinutes is < 1 or > 1440)
        {
            yield return new ValidationResult("必须在 1 到 1440 之间", [nameof(NonOpRepeatWindowMinutes)]);
        }

        if (NonOpRepeatMinCount is < 2 or > 50)
        {
            yield return new ValidationResult("必须在 2 到 50 之间", [nameof(NonOpRepeatMinCount)]);
        }

        if (CrossThreadWindowMinutes is < 1 or > 180)
        {
            yield return new ValidationResult("必须在 1 到 180 之间", [nameof(CrossThreadWindowMinutes)]);
        }

        if (CrossThreadMinThreads is < 2 or > 50)
        {
            yield return new ValidationResult("必须在 2 到 50 之间", [nameof(CrossThreadMinThreads)]);
        }

        if (OpSelfBumpWindowHours is < 1 or > 168)
        {
            yield return new ValidationResult("必须在 1 到 168 之间", [nameof(OpSelfBumpWindowHours)]);
        }

        if (OpSelfBumpMinCount is < 2 or > 50)
        {
            yield return new ValidationResult("必须在 2 到 50 之间", [nameof(OpSelfBumpMinCount)]);
        }

        if (OpOtherReplyExemptMinutes is < 0 or > 1440)
        {
            yield return new ValidationResult("必须在 0 到 1440 之间", [nameof(OpOtherReplyExemptMinutes)]);
        }

        if (GhostDeleteMaxAgeMinutes is < 1 or > 180)
        {
            yield return new ValidationResult("必须在 1 到 180 之间", [nameof(GhostDeleteMaxAgeMinutes)]);
        }

        if (GhostFollowupWaitMinutes is < 1 or > 60)
        {
            yield return new ValidationResult("必须在 1 到 60 之间", [nameof(GhostFollowupWaitMinutes)]);
        }

        if (GhostBumpWindowHours is < 1 or > 168)
        {
            yield return new ValidationResult("必须在 1 到 168 之间", [nameof(GhostBumpWindowHours)]);
        }

        if (GhostBumpMinCount is < 1 or > 20)
        {
            yield return new ValidationResult("必须在 1 到 20 之间", [nameof(GhostBumpMinCount)]);
        }

        if (CleanResetDays is < 1 or > 365)
        {
            yield return new ValidationResult("必须在 1 到 365 之间", [nameof(CleanResetDays)]);
        }
    }
}
