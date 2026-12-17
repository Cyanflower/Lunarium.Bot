using System.ComponentModel.DataAnnotations;

using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.LocalHttp;

namespace Lunarium.Bot.Archive.Model;

/// <summary>
/// Archive 机器人的完整配置（对应 <c>appsettings.json</c>）。
/// <para>
/// 公共节（<c>DeployerConfig</c> / <c>HealthConfig</c> / <c>RpcConfig</c> / <c>GuildConfigs</c>）继承自
/// <see cref="BotConfig{TGuildConfig}"/>；本机 HTTP RPC 监听配置位于 <c>RpcConfig.Local</c>（默认端口 <c>52002</c>）。
/// </para>
/// </summary>
public sealed class ArchiveConfig : BotConfig<GuildConfig>
{
    /// <summary>内部 HTTP RPC 服务端默认监听端口（52001 在生产服务器为数据库端口）。</summary>
    public const int DefaultRpcPort = 52002;

    /// <summary>归档任务的执行间隔（分钟）。</summary>
    public int IntervalMin { get; set; } = ArchiveConfigLimits.DefaultIntervalMin;

    public ArchiveConfig()
    {
        RpcConfig = new RpcConfig
        {
            Local = new LocalRpcServerConfig
            {
                Enabled = false,
                Host = "127.0.0.1",
                Port = DefaultRpcPort,
            },
        };
    }

    protected override IEnumerable<ValidationResult> ValidateAdditional(ValidationContext validationContext)
    {
        if (!ArchiveConfigLimits.IsValidInterval(IntervalMin))
        {
            yield return new ValidationResult(
                $"必须在 {ArchiveConfigLimits.IntervalInclusiveMin} 到 {ArchiveConfigLimits.IntervalInclusiveMax} 分钟之间，当前值为 {IntervalMin}",
                [nameof(IntervalMin)]);
        }
    }
}

/// <summary>
/// 单个部署服务器的归档配置。
/// </summary>
public sealed class GuildConfig : IValidatableObject
{
    /// <summary>
    /// 允许保留的活跃帖子数。归档时按活跃度从低到高归档，直到不超过该值。
    /// </summary>
    public int ArchiveLimit { get; set; } = 970;

    /// <summary>
    /// 需要维护置顶状态的父频道ID。
    /// <para>
    /// 空列表 = 监控全部父频道；非空时只监控列表内的频道。
    /// 监控中的置顶帖不参与归档，并会从归档额度里扣掉（普通线程额度 = ArchiveLimit - 置顶帖数）。
    /// </para>
    /// </summary>
    public List<ulong> PinnedMonitoringChannelIds { get; set; } = new();

    /// <summary>
    /// 管理频道ID。该频道应仅管理组可见：
    /// <list type="number">
    ///   <item>置顶告警卡片发到这里，卡片按钮只能在这里点；</item>
    ///   <item>所有 <c>/维护</c> 命令与配置面板也只能在这里使用。</item>
    /// </list>
    /// 为 0 时不做频道收窄（仅靠角色规则），且置顶监控静默：不建告警、也不自动恢复。
    /// </summary>
    public ulong StaffChannelId { get; set; }

    /// <summary>
    /// 审计日志频道ID。优先归档、锁帖/解锁等操作产生的审计卡片发到这里。
    /// 为 0 时回退到 <see cref="StaffChannelId"/>。
    /// </summary>
    public ulong AuditLogChannelId { get; set; }

    /// <summary>
    /// 定时归档执行报告（仪表盘）频道ID。
    /// 为 0 时回退到全局 <c>DeployerConfig.LogChannelId</c>。
    /// </summary>
    public ulong DashboardChannelId { get; set; }

    /// <summary>
    /// 允许处理归档 / 置顶告警的服务器身份组ID。
    /// <para>
    /// 空列表表示只有部署者 / 维护者可以操作。
    /// </para>
    /// </summary>
    public List<ulong> StaffRoleIds { get; set; } = new();

    /// <summary>复制一份可安全编辑的配置快照。</summary>
    public GuildConfig GetDeepCopy()
    {
        return new GuildConfig
        {
            ArchiveLimit = ArchiveLimit,
            PinnedMonitoringChannelIds = (PinnedMonitoringChannelIds ?? []).ToList(),
            StaffChannelId = StaffChannelId,
            AuditLogChannelId = AuditLogChannelId,
            DashboardChannelId = DashboardChannelId,
            StaffRoleIds = (StaffRoleIds ?? []).ToList(),
        };
    }

    /// <summary>审计卡片的实际发送频道：优先 <see cref="AuditLogChannelId"/>，未配置时回退到 <see cref="StaffChannelId"/>。</summary>
    public ulong ResolveAuditChannelId()
        => AuditLogChannelId != 0 ? AuditLogChannelId : StaffChannelId;

    /// <summary>仪表盘（定时归档执行报告）的实际发送频道：优先 <see cref="DashboardChannelId"/>，未配置时回退到全局 <c>LogChannelId</c>。</summary>
    public ulong ResolveDashboardChannelId(ulong fallbackChannelId)
        => DashboardChannelId != 0 ? DashboardChannelId : fallbackChannelId;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!ArchiveConfigLimits.IsValidLimit(ArchiveLimit))
        {
            yield return new ValidationResult(
                $"必须在 {ArchiveConfigLimits.LimitInclusiveMin} 到 {ArchiveConfigLimits.LimitExclusiveMax - 1} 之间，当前值为 {ArchiveLimit}",
                [nameof(ArchiveLimit)]);
        }

        foreach (var result in ConfigValidation.CheckIdList(
                     PinnedMonitoringChannelIds,
                     nameof(PinnedMonitoringChannelIds)))
        {
            yield return result;
        }

        if (PinnedMonitoringChannelIds is { Count: > 0 } && StaffChannelId == 0)
        {
            yield return new ValidationResult(
                "配置了 PinnedMonitoringChannelIds 时不能为 0",
                [nameof(StaffChannelId)]);
        }

        foreach (var result in ConfigValidation.CheckIdList(
                     StaffRoleIds,
                     nameof(StaffRoleIds)))
        {
            yield return result;
        }
    }
}
