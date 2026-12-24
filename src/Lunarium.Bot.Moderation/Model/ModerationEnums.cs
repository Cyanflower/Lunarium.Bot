using System.Text.Json.Serialization;

namespace Lunarium.Bot.Moderation.Model;

/// <summary>论坛风控规则分类。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ModerationRuleKind>))]
public enum ModerationRuleKind
{
    /// <summary>非 OP：单帖超频顶帖（不区分新老帖，按 2m burst 合并：1 小时 &gt; 2 次或 24 小时 &gt; 12 次，已删消息仍计入）。</summary>
    NonOpSingleThreadFreq,

    /// <summary>非 OP：10 分钟内在 ≥ 16 个不同帖子发送低信息量消息。</summary>
    NonOpCrossThreadSweep,

    /// <summary>OP：30 天内新帖单帖超频（1 小时 &gt; 2 次或 24 小时 &gt; 12 次低信息量自顶）。</summary>
    OpNewThreadFreq,

    /// <summary>OP：超过 30 天老帖单帖冷却违规（&lt; 60m 单次立即触发；60~110m 24h 累计 ≥ 2 次）。</summary>
    OpOldThreadCooldown,

    /// <summary>OP：超过 30 天老帖同一大分区多作品 A/B 双滑窗节奏违规（均不满足 110m≤5 与 345m≤15）。</summary>
    OpOldMultiThreadRhythm,

    /// <summary>全员：检测到疑似自动化脚本顶帖节律（高度等间隔周期 / 固定延时高频自删 / 规律多帖轮巡）。</summary>
    ScriptPatternSuspected,

    /// <summary>管理人工判定（如反规避条款、人工举报核实）。</summary>
    ManualAntiEvasion,

    /// <summary>已退役历史规则：仅保留用于反序列化旧单据与账本。</summary>
    NonOpSameThreadRepeat,

    /// <summary>已退役历史规则：仅保留用于反序列化旧单据与账本。</summary>
    OpHighFreqSelfBump,

    /// <summary>已退役历史规则：仅保留用于反序列化旧单据与账本。</summary>
    OpGhostBump,
}

/// <summary>删除消息的动作来源（结合 Discord Audit Log 判定）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeleteActorKind>))]
public enum DeleteActorKind
{
    /// <summary>未开启 ViewAuditLog、非短命删除或未能确定删除者。</summary>
    Unknown,

    /// <summary>审计日志中无管理员删消息记录，推断为作者自行删除。</summary>
    Self,

    /// <summary>审计日志命中他人（管理员/其他 Bot）删除。</summary>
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
        ModerationRuleKind.NonOpSingleThreadFreq => "非 OP · 单帖超频顶帖",
        ModerationRuleKind.NonOpCrossThreadSweep => "非 OP · 跨贴连续扫版",
        ModerationRuleKind.OpNewThreadFreq => "OP · 新帖单帖超频",
        ModerationRuleKind.OpOldThreadCooldown => "OP · 老帖单帖冷却违规",
        ModerationRuleKind.OpOldMultiThreadRhythm => "OP · 老帖多作品节奏违规",
        ModerationRuleKind.ScriptPatternSuspected => "全员红线 · 疑似脚本顶帖",
        ModerationRuleKind.ManualAntiEvasion => "管理核实 · 反规避/人工处罚",
        ModerationRuleKind.NonOpSameThreadRepeat => "非 OP · 同贴连续重复刷屏（历史规则）",
        ModerationRuleKind.OpHighFreqSelfBump => "OP · 高频自顶（历史规则）",
        ModerationRuleKind.OpGhostBump => "OP · 幽灵顶帖（历史规则）",
        _ => kind.ToString(),
    };

    /// <summary>面向对外脱敏处罚公示的违规类型名称。</summary>
    public static string DescribeForPublicity(this ModerationRuleKind kind) => kind switch
    {
        ModerationRuleKind.NonOpSingleThreadFreq => "单帖高频纯顶帖",
        ModerationRuleKind.NonOpCrossThreadSweep => "跨贴连续扫版",
        ModerationRuleKind.OpNewThreadFreq => "新帖单帖高频自顶",
        ModerationRuleKind.OpOldThreadCooldown => "老帖单帖高频自顶",
        ModerationRuleKind.OpOldMultiThreadRhythm => "老帖多作品集中超频捞帖",
        ModerationRuleKind.ScriptPatternSuspected => "疑似脚本/自动顶帖",
        ModerationRuleKind.ManualAntiEvasion => "违反论坛秩序 / 反规避条款",
        ModerationRuleKind.NonOpSameThreadRepeat => "同贴重复刷屏",
        ModerationRuleKind.OpHighFreqSelfBump => "高频恶意自顶",
        ModerationRuleKind.OpGhostBump => "幽灵顶帖（发后删除）",
        _ => "违反论坛秩序",
    };

    /// <summary>面向被提醒用户的中性私信说明（不包含内部审单视角措辞或 AI 调查细节）。</summary>
    public static string DescribeForUserNotice(this ModerationRuleKind kind) => kind switch
    {
        ModerationRuleKind.NonOpSingleThreadFreq => "同一帖子内非对话情况下高频发送无实质内容的纯顶帖消息",
        ModerationRuleKind.NonOpCrossThreadSweep => "短时间内在大量不同帖子连续发送无实质内容的纯水回复",
        ModerationRuleKind.OpNewThreadFreq => "30 天内新帖在单帖保护底线外高频纯自顶",
        ModerationRuleKind.OpOldThreadCooldown => "超过 30 天的老帖在同一帖子内纯自顶间隔过短",
        ModerationRuleKind.OpOldMultiThreadRhythm => "超过 30 天的多篇老帖超出 A/B 两种集中捞帖节奏上限",
        ModerationRuleKind.ScriptPatternSuspected => "发言呈现异常规律或机械操作特征，请遵守禁止脚本顶帖规范",
        ModerationRuleKind.ManualAntiEvasion => "经社区审核触发论坛秩序或反规避规则",
        ModerationRuleKind.NonOpSameThreadRepeat => "同一帖子内短时间连续发送多条重复内容",
        ModerationRuleKind.OpHighFreqSelfBump => "在自己名下帖子中无他人互动的情况下高频自顶",
        ModerationRuleKind.OpGhostBump => "在自己名下帖子中短时间内反复发送并删除消息顶帖",
        _ => "触发论坛秩序规则",
    };

    public static bool IsOpRule(this ModerationRuleKind kind) =>
        kind is ModerationRuleKind.OpNewThreadFreq
            or ModerationRuleKind.OpOldThreadCooldown
            or ModerationRuleKind.OpOldMultiThreadRhythm
            or ModerationRuleKind.OpHighFreqSelfBump
            or ModerationRuleKind.OpGhostBump;
}
