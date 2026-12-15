namespace Lunarium.Bot.Proto.Archive;

/// <summary>
/// 添加或更新优先归档的请求（<see cref="ArchiveProtoRoutes.PriorityAdd"/>）。
/// </summary>
public readonly record struct PriorityArchiveAddRequest
{
    /// <summary>目标服务器 Id。</summary>
    public required ulong GuildId { get; init; }

    /// <summary>目标帖子（线程）Id。</summary>
    public required ulong ThreadId { get; init; }

    /// <summary>发起操作的管理员用户 Id（写入归档记录的 <c>AddedBy</c>）。</summary>
    public required ulong OperatorId { get; init; }

    /// <summary>操作原因（必填，Trim 后不超过 200 字）。</summary>
    public required string Reason { get; init; }

    /// <summary>优先归档到期时间（UTC）；<c>null</c> 表示永久。</summary>
    public DateTimeOffset? ExpireAt { get; init; }

    /// <summary>
    /// 是否先立即归档目标帖子再落盘。
    /// 为 <c>true</c> 时若 Discord 归档失败（如 403），服务端直接失败返回且不落盘。
    /// </summary>
    public bool ArchiveImmediately { get; init; }

    /// <summary>
    /// 为 <c>true</c> 时仅延长不缩短：若该帖已有永久记录或更晚的到期时间，则保留原有到期时间。
    /// </summary>
    public bool OnlyExtendExpiration { get; init; }

    /// <summary>请求流水号，用于服务端短时幂等去重与全链路日志追踪。</summary>
    public required string SequenceId { get; init; }
}

/// <summary>
/// 添加或更新优先归档的响应（<see cref="ArchiveProtoRoutes.PriorityAdd"/>）。
/// </summary>
public readonly record struct PriorityArchiveAddResponse
{
    /// <summary>是否为覆盖/更新既有记录（<c>false</c> 表示新增）。</summary>
    public bool IsUpdated { get; init; }

    /// <summary>实际生效的到期时间（UTC）；<c>null</c> 表示永久。</summary>
    public DateTimeOffset? EffectiveExpireAt { get; init; }

    /// <summary>非 200 响应时的中文失败原因；200 时为 <c>null</c>。</summary>
    public string? Message { get; init; }
}

/// <summary>
/// 移除优先归档记录的请求（<see cref="ArchiveProtoRoutes.PriorityRemove"/>）。
/// 仅移除本地记录，不解除帖子当前的归档状态；目标不在列表中时服务端返回 <c>404</c>。
/// </summary>
public readonly record struct PriorityArchiveRemoveRequest
{
    /// <summary>目标服务器 Id。</summary>
    public required ulong GuildId { get; init; }

    /// <summary>目标帖子（线程）Id。</summary>
    public required ulong ThreadId { get; init; }

    /// <summary>发起操作的管理员用户 Id。</summary>
    public required ulong OperatorId { get; init; }

    /// <summary>请求流水号，用于服务端短时幂等去重与全链路日志追踪。</summary>
    public required string SequenceId { get; init; }
}

/// <summary>
/// 通用简单响应（用于无需额外返回字段的操作）。
/// </summary>
public readonly record struct SimpleArchiveResponse
{
    /// <summary>非 200 响应时的中文失败原因；200 时为 <c>null</c>。</summary>
    public string? Message { get; init; }
}
