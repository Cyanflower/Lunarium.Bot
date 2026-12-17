using System.ComponentModel.DataAnnotations;

using Lunarium.Bot.AI;
using Lunarium.Bot.AI.Interaction;
using Lunarium.Bot.Framework.Configuration;

namespace Lunarium.Bot.Ticket.Model;

/// <summary>
/// Ticket 机器人的完整配置（对应 <c>appsettings.json</c>）。
/// <para>
/// 公共节（<c>DeployerConfig</c> / <c>HealthConfig</c> / <c>RpcConfig</c> / <c>GuildConfigs</c>）继承自
/// <see cref="BotConfig{TGuildConfig}"/>，LLM 审核建议配置位于 <see cref="AiConfig"/>。
/// </para>
/// </summary>
public sealed class TicketConfig : BotConfig<GuildConfig>, IAiConfigHost
{
    /// <summary>LLM 审核建议配置（支持免重启热更新；默认关闭思考、超时 30 秒）。</summary>
    public AiConfig AiConfig { get; set; } = new()
    {
        ReasoningEffort = nameof(AiReasoningEffort.None),
        RequestTimeoutSeconds = 30,
    };

    protected override IEnumerable<ValidationResult> ValidateAdditional(ValidationContext validationContext) =>
        ConfigValidation.Check(AiConfig, nameof(AiConfig));
}

/// <summary>
/// 单个服务器的专属配置。
/// <para>
/// Discord 中 channel 和 role 都必然归属唯一一个服务器（channel → guild、role → guild 都是函数关系），
/// 因此这类配置必须按服务器存放。放到全局会导致：多服务器时工单通知错投到别人的频道、管理员鉴权在多服务器下失效。
/// </para>
/// </summary>
public sealed class GuildConfig : IValidatableObject
{
    /// <summary>
    /// 可以管理工单的管理员身份组ID（角色作用域为本服务器）。
    /// 允许为空（= 该服务器无人可管理工单，相当于关闭管理入口）。
    /// </summary>
    public List<ulong> AllowManageTicketAdminRoleIds { get; set; } = new();

    /// <summary>
    /// 可以提出工单的身份组ID列表（角色作用域为本服务器）。
    /// 允许为空（= 该服务器无人可提出工单，相当于关闭该功能）。
    /// </summary>
    public List<ulong> AllowTicketRoleIds { get; set; } = new();

    /// <summary>投诉入口面板频道ID(入口面板消息发布至此)。</summary>
    [SnowflakeId]
    public ulong EntryPaneChannel { get; set; }

    /// <summary>通知频道ID(新工单通知/跳转链接发送至此)。</summary>
    [SnowflakeId]
    public ulong NotifierChannel { get; set; }

    /// <summary>工单日志频道ID(工单操作记录/日志发送至此)。</summary>
    [SnowflakeId]
    public ulong TicketLogChannel { get; set; }

    /// <summary>工单频道的归属分类ID(新建工单频道时放置于此)。</summary>
    [SnowflakeId]
    public ulong TicketCategory { get; set; }

    /// <summary>
    /// 是否启用本服务器的工单冷却。
    /// <para>
    /// 为 <c>false</c> 时 <see cref="TicketCd"/> 不生效、也不参与校验（可留 0），
    /// 便于测试环境或不需要限流的服务器直接关掉冷却。
    /// </para>
    /// </summary>
    public bool EnableTicketCd { get; set; } = true;

    /// <summary>
    /// 工单冷却时间（小时）：同一用户两次提交工单之间的最小间隔。
    /// 仅在 <see cref="EnableTicketCd"/> 为 <c>true</c> 时生效与校验。
    /// </summary>
    public int TicketCd { get; set; }

    /// <summary>
    /// 待审核工单的自动通过时间（小时）：投诉提交后超过该时长仍无人审核，则自动通过。
    /// 为 <c>0</c> 时表示关闭自动通过（必须由管理员手动审核）。
    /// </summary>
    public int AutoApproveHours { get; set; }

    /// <summary>
    /// 是否对系统自动通过的工单启用"长时间无管理回复"安抚。
    /// <para>
    /// 开启后，自动通过的工单在 <see cref="SootheDelayMinutes"/> 内没有任何管理组发言，
    /// Bot 会向提交人发送一条固定文案的安抚消息，并在通知频道投递提示卡片与 <c>@here</c>。
    /// 手动通过的工单不受影响。
    /// </para>
    /// </summary>
    public bool EnableAutoSoothe { get; set; } = true;

    /// <summary>
    /// 自动通过后等待多久仍无管理组发言就发送安抚消息（分钟）。
    /// 仅在 <see cref="EnableAutoSoothe"/> 为 <c>true</c> 时生效与校验。
    /// </summary>
    public int SootheDelayMinutes { get; set; } = 120;

    /// <summary>
    /// 归档时选择“删除频道”后的倒计时（秒）：归档通告发出后等待该时长再删频道，
    /// 让管理组还能看到最后一条通告。是否删除由归档操作当场指定。
    /// </summary>
    public int ArchiveDeleteCountdownSeconds { get; set; } = 60;

    /// <summary>
    /// 入口面板消息ID（由 Bot 发布面板后回写，不对外展示）。
    /// 非 0 时再次发布将原地更新，避免同一频道出现多份入口面板。
    /// </summary>
    public ulong EntryPaneMessageId { get; set; }

    public GuildConfig GetDeepCopy()
    {
        return new GuildConfig
        {
            // List<ulong> 值类型无引用
            AllowManageTicketAdminRoleIds = AllowManageTicketAdminRoleIds.ToList(),
            // List<ulong> 值类型无引用
            AllowTicketRoleIds = AllowTicketRoleIds.ToList(),
            // ulong
            EntryPaneChannel = EntryPaneChannel,
            // ulong
            NotifierChannel = NotifierChannel,
            // ulong
            TicketLogChannel = TicketLogChannel,
            // ulong
            TicketCategory = TicketCategory,
            // bool
            EnableTicketCd = EnableTicketCd,
            // int
            TicketCd = TicketCd,
            // int
            AutoApproveHours = AutoApproveHours,
            // bool
            EnableAutoSoothe = EnableAutoSoothe,
            // int
            SootheDelayMinutes = SootheDelayMinutes,
            // int
            ArchiveDeleteCountdownSeconds = ArchiveDeleteCountdownSeconds,
            // ulong（Bot 回写，编辑器不得清空）
            EntryPaneMessageId = EntryPaneMessageId,
        };
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (EnableTicketCd && !TicketConfigLimits.IsValidTicketCd(TicketCd))
        {
            yield return new ValidationResult(
                $"必须在 {TicketConfigLimits.TicketCdInclusiveMin} 到 {TicketConfigLimits.TicketCdInclusiveMax} 之间，当前值为 {TicketCd}",
                [nameof(TicketCd)]);
        }

        if (!TicketConfigLimits.IsValidAutoApproveHours(AutoApproveHours))
        {
            yield return new ValidationResult(
                $"必须在 {TicketConfigLimits.AutoApproveHoursInclusiveMin} 到 {TicketConfigLimits.AutoApproveHoursInclusiveMax} 之间（0 表示不自动通过），当前值为 {AutoApproveHours}",
                [nameof(AutoApproveHours)]);
        }

        if (EnableAutoSoothe && !TicketConfigLimits.IsValidSootheDelayMinutes(SootheDelayMinutes))
        {
            yield return new ValidationResult(
                $"必须在 {TicketConfigLimits.SootheDelayMinutesInclusiveMin} 到 {TicketConfigLimits.SootheDelayMinutesInclusiveMax} 分钟之间，当前值为 {SootheDelayMinutes}",
                [nameof(SootheDelayMinutes)]);
        }

        if (!TicketConfigLimits.IsValidArchiveCountdown(ArchiveDeleteCountdownSeconds))
        {
            yield return new ValidationResult(
                $"删除频道倒计时必须在 {TicketConfigLimits.ArchiveCountdownInclusiveMin} 到 {TicketConfigLimits.ArchiveCountdownInclusiveMax} 秒之间，当前值为 {ArchiveDeleteCountdownSeconds}",
                [nameof(ArchiveDeleteCountdownSeconds)]);
        }

        foreach (var result in ConfigValidation.CheckIdList(AllowManageTicketAdminRoleIds, nameof(AllowManageTicketAdminRoleIds)))
        {
            yield return result;
        }

        foreach (var result in ConfigValidation.CheckIdList(AllowTicketRoleIds, nameof(AllowTicketRoleIds)))
        {
            yield return result;
        }
    }
}
