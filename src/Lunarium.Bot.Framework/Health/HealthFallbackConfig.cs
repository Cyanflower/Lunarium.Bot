using System.ComponentModel.DataAnnotations;

using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.Framework.Health;

/// <summary>
/// <c>HealthMonitor</c> 不可用或未启用时的本地回退通知配置（全部属性均带安全默认值，存量 <c>appsettings.json</c> 无需改动）。
/// </summary>
public sealed class HealthFallbackConfig : IValidatableObject
{
    /// <summary>是否启用本地回退 / 直连运维告警（默认开启）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>回退告警目标频道 ID；为 <c>0</c> 时自动回落到 <c>DeployerConfig.LogChannelId</c>。</summary>
    public ulong ChannelId { get; set; }

    /// <summary>触发本地回退 / 直连告警的最低严重度（默认 <see cref="IncidentSeverity.Error"/>，即仅 P0/P1）。</summary>
    public IncidentSeverity MinSeverity { get; set; } = IncidentSeverity.Error;

    /// <summary>非恢复 <see cref="IncidentSeverity.Critical"/> 告警是否 <c>@PrimaryMaintainerId</c>（默认开启）。</summary>
    public bool MentionMaintainerOnCritical { get; set; } = true;

    /// <summary>非恢复 <see cref="IncidentSeverity.Critical"/> 告警是否同时尝试私信主维护者（默认关闭）。</summary>
    public bool DirectMessageOnCritical { get; set; } = false;

    /// <summary>同一 <c>DedupeKey</c> 的冷却合并窗口（分钟，1–1440）。</summary>
    public int DedupeMinutes { get; set; } = 10;

    /// <summary>单 Bot 每分钟最多发送的本地回退 / 直连告警条数（1–60）。</summary>
    public int MaxAlertsPerMinute { get; set; } = 5;

    /// <summary>反向哨兵：Monitor 持续不可达多少秒后本地发送 1 条 P1 失联提醒（0 关闭；开启时 30–3600）。</summary>
    public int MonitorUnreachableAlertSeconds { get; set; } = 120;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (!Enum.IsDefined(MinSeverity))
        {
            yield return new ValidationResult(
                $"必须是 Critical / Error / Warning / Info 之一，当前值为 '{MinSeverity}'",
                [nameof(MinSeverity)]);
        }

        if (DedupeMinutes is < 1 or > 1440)
        {
            yield return new ValidationResult(
                $"必须在 1 到 1440 之间，当前值为 {DedupeMinutes}",
                [nameof(DedupeMinutes)]);
        }

        if (MaxAlertsPerMinute is < 1 or > 60)
        {
            yield return new ValidationResult(
                $"必须在 1 到 60 之间，当前值为 {MaxAlertsPerMinute}",
                [nameof(MaxAlertsPerMinute)]);
        }

        if (MonitorUnreachableAlertSeconds != 0 && MonitorUnreachableAlertSeconds is < 30 or > 3600)
        {
            yield return new ValidationResult(
                $"必须为 0（关闭）或在 30 到 3600 秒之间，当前值为 {MonitorUnreachableAlertSeconds}",
                [nameof(MonitorUnreachableAlertSeconds)]);
        }
    }
}
