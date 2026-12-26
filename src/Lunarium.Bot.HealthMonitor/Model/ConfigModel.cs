using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;

namespace Lunarium.Bot.HealthMonitor.Model;

/// <summary>
/// <c>Lunarium.Bot.HealthMonitor</c> 根配置（对应单文件 <c>appsettings.json</c>）。
/// 公共节（<c>DeployerConfig</c> / <c>HealthConfig</c> / <c>RpcConfig</c> / <c>GuildConfigs</c>）继承自
/// <see cref="BotConfig{TGuildConfig}"/>；本进程自身不向自己上报健康状态，<c>HealthConfig.Enabled</c> 保持关闭。
/// </summary>
public sealed class HealthMonitorConfig : BotConfig<GuildConfig>
{
    /// <summary>HealthMonitor 监听本机健康上报的默认端口。</summary>
    public const int DefaultRpcPort = 52000;

    /// <summary>监控判定、采样、刷新与历史保留参数。</summary>
    public MonitorOptions MonitorOptions { get; set; } = new();

    protected override IEnumerable<ValidationResult> ValidateAdditional(ValidationContext validationContext)
    {
        foreach (var result in ConfigValidation.Check(MonitorOptions, nameof(MonitorOptions)))
        {
            yield return result;
        }
    }
}

/// <summary>
/// 单个服务器的健康监控频道配置。
/// </summary>
public sealed class GuildConfig : IValidatableObject
{
    /// <summary>展示板专用频道 ID（仅原地编辑，不发送告警）。</summary>
    [SnowflakeId]
    public ulong DashboardChannelId { get; set; }

    /// <summary>异常与恢复告警频道 ID。</summary>
    [SnowflakeId]
    public ulong AlertChannelId { get; set; }

    /// <summary>高优告警（Critical / Important Job 失败 / 双开冲突）是否 <c>@</c> 维护者（涵盖 <c>DeployerConfig.PrimaryMaintainerId</c>、<see cref="MaintainerIds"/> 与 <see cref="MaintainerRoleIds"/>）。</summary>
    public bool MentionMaintainerOnCritical { get; set; } = true;

    /// <summary>高优告警中需要 <c>@</c> 的维护者身份组 ID 列表（可选，允许 <see langword="null"/> 或空数组，元素不得为 0）。</summary>
    public ulong[]? MaintainerRoleIds { get; set; }

    /// <summary>高优告警中需要 <c>@</c> 的维护者用户 ID 列表（可选，允许 <see langword="null"/> 或空数组，元素不得为 0；会与 <c>DeployerConfig.PrimaryMaintainerId</c> 去重合并）。</summary>
    public ulong[]? MaintainerIds { get; set; }

    /// <summary>高优告警是否同时尝试私信主维护者。</summary>
    public bool DirectMessageMaintainerOnCritical { get; set; } = false;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MaintainerRoleIds is not null)
        {
            foreach (var result in ConfigValidation.CheckIdList(MaintainerRoleIds, nameof(MaintainerRoleIds)))
            {
                yield return result;
            }
        }

        if (MaintainerIds is not null)
        {
            foreach (var result in ConfigValidation.CheckIdList(MaintainerIds, nameof(MaintainerIds)))
            {
                yield return result;
            }
        }
    }
}

/// <summary>
/// 监控服务全局运行参数。
/// </summary>
public sealed class MonitorOptions : IValidatableObject
{
    /// <summary>向注册 Bot 下发的心跳间隔（秒，5–300）。</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 15;

    /// <summary>判定心跳超时的阈值（秒，10–1800，且须 ≥ <see cref="HeartbeatIntervalSeconds"/> × 2）。</summary>
    public int HeartbeatTimeoutSeconds { get; set; } = 45;

    /// <summary>收到优雅停机报备后的重启宽限时间（秒，15–600）。</summary>
    public int ShutdownGraceSeconds { get; set; } = 90;

    /// <summary>状态巡检对账周期（秒，5–60）。</summary>
    public int EvaluateIntervalSeconds { get; set; } = 10;

    /// <summary>宿主机系统指标采样周期（秒，10–300）。</summary>
    public int SystemSampleIntervalSeconds { get; set; } = 60;

    /// <summary>展示板兜底刷新周期（秒，15–300）。</summary>
    public int DashboardRefreshSeconds { get; set; } = 180;

    /// <summary>单个 Bot 保留的 Job 执行历史环形缓冲容量（1–200）。</summary>
    public int JobHistoryCapacity { get; set; } = 20;

    /// <summary>单个 Bot 保留的 Incident 历史环形缓冲容量（1–200）。</summary>
    public int IncidentHistoryCapacity { get; set; } = 20;

    /// <summary>同一 <c>DedupeKey</c> 的 Incident 合并冷却窗口（分钟，1–1440）。</summary>
    public int IncidentDedupeMinutes { get; set; } = 10;

    /// <summary>是否在判定失联时调用只读 systemd/journald 诊断探查（非 systemd 环境自动降级）。</summary>
    public bool EnableSystemdProbe { get; set; } = true;

    /// <summary>宿主机磁盘容量采样挂载点（默认 <c>/</c>）。</summary>
    public string DiskMountPath { get; set; } = "/";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (HeartbeatIntervalSeconds is < 5 or > 300)
        {
            yield return new ValidationResult(
                $"必须在 5 到 300 之间，当前值为 {HeartbeatIntervalSeconds}",
                [nameof(HeartbeatIntervalSeconds)]);
        }

        if (HeartbeatTimeoutSeconds is < 10 or > 1800)
        {
            yield return new ValidationResult(
                $"必须在 10 到 1800 之间，当前值为 {HeartbeatTimeoutSeconds}",
                [nameof(HeartbeatTimeoutSeconds)]);
        }
        else if (HeartbeatIntervalSeconds >= 5 && HeartbeatTimeoutSeconds < HeartbeatIntervalSeconds * 2)
        {
            yield return new ValidationResult(
                $"必须不小于 {nameof(HeartbeatIntervalSeconds)} 的 2 倍（>= {HeartbeatIntervalSeconds * 2}），当前值为 {HeartbeatTimeoutSeconds}",
                [nameof(HeartbeatTimeoutSeconds)]);
        }

        if (ShutdownGraceSeconds is < 15 or > 600)
        {
            yield return new ValidationResult(
                $"必须在 15 到 600 之间，当前值为 {ShutdownGraceSeconds}",
                [nameof(ShutdownGraceSeconds)]);
        }

        if (EvaluateIntervalSeconds is < 5 or > 60)
        {
            yield return new ValidationResult(
                $"必须在 5 到 60 之间，当前值为 {EvaluateIntervalSeconds}",
                [nameof(EvaluateIntervalSeconds)]);
        }

        if (SystemSampleIntervalSeconds is < 10 or > 300)
        {
            yield return new ValidationResult(
                $"必须在 10 到 300 之间，当前值为 {SystemSampleIntervalSeconds}",
                [nameof(SystemSampleIntervalSeconds)]);
        }

        if (DashboardRefreshSeconds is < 15 or > 300)
        {
            yield return new ValidationResult(
                $"必须在 15 到 300 之间，当前值为 {DashboardRefreshSeconds}",
                [nameof(DashboardRefreshSeconds)]);
        }

        if (JobHistoryCapacity is < 1 or > 200)
        {
            yield return new ValidationResult(
                $"必须在 1 到 200 之间，当前值为 {JobHistoryCapacity}",
                [nameof(JobHistoryCapacity)]);
        }

        if (IncidentHistoryCapacity is < 1 or > 200)
        {
            yield return new ValidationResult(
                $"必须在 1 到 200 之间，当前值为 {IncidentHistoryCapacity}",
                [nameof(IncidentHistoryCapacity)]);
        }

        if (IncidentDedupeMinutes is < 1 or > 1440)
        {
            yield return new ValidationResult(
                $"必须在 1 到 1440 之间，当前值为 {IncidentDedupeMinutes}",
                [nameof(IncidentDedupeMinutes)]);
        }

        if (string.IsNullOrWhiteSpace(DiskMountPath))
        {
            yield return new ValidationResult("不能为空", [nameof(DiskMountPath)]);
        }
    }
}
