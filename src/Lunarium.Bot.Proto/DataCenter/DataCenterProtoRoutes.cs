namespace Lunarium.Bot.Proto.DataCenter;

/// <summary>
/// <c>Lunarium.Bot.DataCenter</c> 内部 HTTP RPC 路由常量（全部使用 <c>POST</c> + <c>application/json</c>）。
/// <para>
/// HTTP 状态码统一约定：
/// <list type="bullet">
///   <item><c>200 OK</c>：执行成功（含同一 <c>sequenceId</c> 在 10 分钟内的幂等重放），响应体不包含 <c>message</c> 字段。</item>
///   <item><c>400 BadRequest</c>：参数非法（JSON 无效、缺必填字段、超长、非法 URI 等），响应体仅含 <c>message</c>。</item>
///   <item><c>401 Unauthorized</c>：内部鉴权 Token（<c>X-Internal-Token</c>）校验失败，响应体仅含 <c>message</c>。</item>
///   <item><c>404 NotFound</c>：库中未找到对应 <c>threadId</c> 或帖子已软删除，响应体仅含 <c>message</c>。</item>
///   <item><c>500 InternalServerError</c>：服务端或数据库异常（可复用原 <c>sequenceId</c> 重试），响应体仅含 <c>message</c>。</item>
/// </list>
/// </para>
/// </summary>
public static class DataCenterProtoRoutes
{
    /// <summary>通知 DataCenter 指定论坛帖子发生了一次外部作品更新（如作品 Bot 发布）。</summary>
    public const string WorkUpdated = "/api/datacenter/work/updated";
}
