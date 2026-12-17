using System.Text.Json.Serialization;

namespace Lunarium.Bot.Moderation.Model;

/// <summary>论坛风控规则分类。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ModerationRuleKind>))]
public enum ModerationRuleKind
{
    /// <summary>非 OP：同贴 1 小时内连续发送 ≥ 3 条相同内容（strict_key）。</summary>
    NonOpSameThreadRepeat,

    /// <summary>非 OP：10 分钟内在 ≥ 4 个不同帖子发送低信息量消息。</summary>
    NonOpCrossThreadSweep,

    /// <summary>OP：24 小时内无他人回复插入，名下帖子累计 ≥ 5 次低信息量自顶。</summary>
    OpHighFreqSelfBump,

    /// <summary>OP：发消息后 30 分钟内自删且 10 分钟内未补发实质更新，24 小时累计 ≥ 2 次。</summary>
    OpGhostBump,

    /// <summary>管理人工判定（如反规避条款、人工举报核实）。</summary>
    ManualAntiEvasion,
}

/// <summary>删除消息的动作来源（结合 Discord Audit Log 判定）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeleteActorKind>))]
public enum DeleteActorKind
{
    /// <summary>未开启 ViewAuditLog 或未能确定删除者。</summary>
    Unknown,

    /// <summary>审计日志中无管理员删帖记录，推断为作者自行删除。</summary>
    Self,

    /// <summary>审计日志命中他人（管理员/其他 Bot）删除，不计幽灵顶帖。</summary>
    Moderator,
}

/// <summary>对涉事帖子要下发给 Archive RPC 的动作类型。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ThreadEnforcementAction>))]
public enum ThreadEnforcementAction
{
    None,
    PriorityArchive,
    ThreadLock,
}

public static class ModerationRuleKindExtensions
{
    /// <summary>面向管理频道的规则说明。</summary>
    public static string DescribeForStaff(this ModerationRuleKind kind) => kind switch
    {
        ModerationRuleKind.NonOpSameThreadRepeat => "非 OP · 同贴连续重复刷屏",
        ModerationRuleKind.NonOpCrossThreadSweep => "非 OP · 跨贴连续扫楼",
        ModerationRuleKind.OpHighFreqSelfBump => "OP · 高频自顶",
        ModerationRuleKind.OpGhostBump => "OP · 幽灵顶帖",
        ModerationRuleKind.ManualAntiEvasion => "管理核实 · 反规避/人工处罚",
        _ => kind.ToString(),
    };

    /// <summary>面向对外脱敏处罚公示的违规类型名称。</summary>
    public static string DescribeForPublicity(this ModerationRuleKind kind) => kind switch
    {
        ModerationRuleKind.NonOpSameThreadRepeat => "同贴重复刷屏",
        ModerationRuleKind.NonOpCrossThreadSweep => "跨贴连续扫楼",
        ModerationRuleKind.OpHighFreqSelfBump => "高频恶意自顶",
        ModerationRuleKind.OpGhostBump => "幽灵顶帖（发后删除）",
        ModerationRuleKind.ManualAntiEvasion => "违反论坛秩序 / 反规避条款",
        _ => "违反论坛秩序",
    };

    /// <summary>面向被提醒用户的中性私信说明（不包含内部审单视角措辞或 AI 调查细节）。</summary>
    public static string DescribeForUserNotice(this ModerationRuleKind kind) => kind switch
    {
        ModerationRuleKind.NonOpSameThreadRepeat => "同一帖子内短时间连续发送多条重复内容",
        ModerationRuleKind.NonOpCrossThreadSweep => "短时间内在多个不同帖子连续发送低信息量回复",
        ModerationRuleKind.OpHighFreqSelfBump => "在自己名下帖子中无他人互动的情况下高频自顶",
        ModerationRuleKind.OpGhostBump => "在自己名下帖子中短时间内反复发送并删除消息顶帖",
        ModerationRuleKind.ManualAntiEvasion => "经社区审核触发论坛秩序或反规避规则",
        _ => "触发论坛秩序规则",
    };

    public static bool IsOpRule(this ModerationRuleKind kind) =>
        kind is ModerationRuleKind.OpHighFreqSelfBump or ModerationRuleKind.OpGhostBump;
}
