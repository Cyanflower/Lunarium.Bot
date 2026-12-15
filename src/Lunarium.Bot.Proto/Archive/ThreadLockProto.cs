namespace Lunarium.Bot.Proto.Archive;

/// <summary>
/// 归档并锁定帖子的请求（<see cref="ArchiveProtoRoutes.ThreadLock"/>）。
/// 服务端校验置顶保护后先执行锁帖与归档，成功后再写入持久化记录并在到期时自动解锁。
/// </summary>
public readonly record struct ThreadLockRequest
{
    /// <summary>目标服务器 Id。</summary>
    public required ulong GuildId { get; init; }

    /// <summary>目标帖子（线程）Id。</summary>
    public required ulong ThreadId { get; init; }

    /// <summary>发起操作的管理员用户 Id。</summary>
    public required ulong OperatorId { get; init; }

    /// <summary>锁帖原因（必填，Trim 后不超过 200 字）。</summary>
    public required string Reason { get; init; }

    /// <summary>自动解锁时间（UTC）；<c>null</c> 表示永久锁帖（仍写入本地记录以便追踪与保护）。</summary>
    public DateTimeOffset? ExpireAt { get; init; }

    /// <summary>
    /// 为 <c>true</c> 时仅延长不缩短：若该帖已有永久锁帖记录或更晚的解锁时间，则保留原有解锁时间。
    /// </summary>
    public bool OnlyExtendExpiration { get; init; }

    /// <summary>请求流水号，用于服务端短时幂等去重与全链路日志追踪。</summary>
    public required string SequenceId { get; init; }
}

/// <summary>
/// 归档并锁定帖子的响应（<see cref="ArchiveProtoRoutes.ThreadLock"/>）。
/// </summary>
public readonly record struct ThreadLockResponse
{
    /// <summary>是否为覆盖/更新既有锁帖记录（<c>false</c> 表示新增）。</summary>
    public bool IsUpdated { get; init; }

    /// <summary>实际生效的自动解锁时间（UTC）；<c>null</c> 表示永久锁帖。</summary>
    public DateTimeOffset? EffectiveExpireAt { get; init; }

    /// <summary>非 200 响应时的中文失败原因；200 时为 <c>null</c>。</summary>
    public string? Message { get; init; }
}

/// <summary>
/// 解除帖子锁定的请求（<see cref="ArchiveProtoRoutes.ThreadUnlock"/>）。
/// 服务端以 Discord 真实状态为准执行解锁，并同步清理本地定时解锁记录。
/// </summary>
public readonly record struct ThreadUnlockRequest
{
    /// <summary>目标服务器 Id。</summary>
    public required ulong GuildId { get; init; }

    /// <summary>目标帖子（线程）Id。</summary>
    public required ulong ThreadId { get; init; }

    /// <summary>发起操作的管理员用户 Id。</summary>
    public required ulong OperatorId { get; init; }

    /// <summary>
    /// 解锁后是否保持归档状态（为 <c>true</c> 时先解档解锁，再重新归档，防止帖子回到活跃列表）。
    /// </summary>
    public bool KeepArchived { get; init; }

    /// <summary>请求流水号，用于服务端短时幂等去重与全链路日志追踪。</summary>
    public required string SequenceId { get; init; }
}

/// <summary>
/// 解除帖子锁定的响应（<see cref="ArchiveProtoRoutes.ThreadUnlock"/>）。
/// </summary>
public readonly record struct ThreadUnlockResponse
{
    /// <summary>操作前该帖子在 Discord 上是否确实处于锁定状态（<c>false</c> 表示原本即未锁定）。</summary>
    public bool WasLocked { get; init; }

    /// <summary>非 200 响应时的中文失败原因；200 时为 <c>null</c>。</summary>
    public string? Message { get; init; }
}
