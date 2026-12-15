namespace Lunarium.Bot.Proto.Archive;

/// <summary>
/// <c>Lunarium.Bot.Archive</c> 内部 HTTP RPC 路由常量（全部使用 <c>POST</c> + <c>application/json</c>）。
/// <para>
/// HTTP 状态码统一约定：
/// <list type="bullet">
///   <item><c>200 OK</c>：执行成功（含同一 <c>SequenceId</c> 的幂等重放）。</item>
///   <item><c>400 BadRequest</c>：参数非法（缺必填字段、原因超长、到期时间已过期等）。</item>
///   <item><c>401 Unauthorized</c>：内部鉴权 Token 校验失败。</item>
///   <item><c>403 Forbidden</c>：Discord 拒绝操作（如 Bot 缺少「管理线程」权限）。</item>
///   <item><c>404 NotFound</c>：服务器未配置归档、目标帖子不存在，或移除时记录不在优先归档列表中。</item>
///   <item><c>409 Conflict</c>：置顶保护冲突（目标帖当前置顶或存在待处理的置顶监控告警）。</item>
///   <item><c>500 InternalServerError</c>：内部异常或上游暂时不可用。</item>
/// </list>
/// </para>
/// </summary>
public static class ArchiveProtoRoutes
{
    /// <summary>添加或更新优先归档帖子。</summary>
    public const string PriorityAdd = "/api/archive/priority/add";

    /// <summary>移除优先归档记录（不解除帖子当前的归档状态）。</summary>
    public const string PriorityRemove = "/api/archive/priority/remove";

    /// <summary>归档并锁定帖子（支持设定自动解锁时间或永久锁定）。</summary>
    public const string ThreadLock = "/api/archive/lock";

    /// <summary>解除帖子锁定（以 Discord 真实状态为准，并同步清理本地定时解锁记录）。</summary>
    public const string ThreadUnlock = "/api/archive/unlock";
}
