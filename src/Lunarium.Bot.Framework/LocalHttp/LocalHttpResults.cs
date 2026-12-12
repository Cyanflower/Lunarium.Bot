using System.Net;

namespace Lunarium.Bot.Framework.LocalHttp;

/// <summary>服务端 Handler 返回的 RPC 结果（状态码 + 响应体）。</summary>
public readonly record struct RpcResult<TRes>(HttpStatusCode StatusCode, TRes Body)
{
    /// <summary>构造一个 <c>200 OK</c> 结果。</summary>
    public static RpcResult<TRes> Ok(TRes body) => new(HttpStatusCode.OK, body);

    /// <summary>构造一个指定状态码的结果。</summary>
    public static RpcResult<TRes> Status(HttpStatusCode statusCode, TRes body) => new(statusCode, body);
}

/// <summary>客户端调用结果。</summary>
/// <param name="TransportSucceeded">是否成功完成 HTTP 传输（状态码不为 <see langword="null"/> 基本等价）。</param>
/// <param name="StatusCode">服务端返回的状态码；传输失败时为 <see langword="null"/>。</param>
/// <param name="Body">仅 2xx 成功且解析通过时有值；非 2xx 或失败时为 <see langword="default"/>。</param>
/// <param name="ErrorMessage">传输失败、解析失败，或非 2xx 响应中提取的可读错误说明。</param>
public readonly record struct RpcCallResult<TRes>(
    bool TransportSucceeded,
    HttpStatusCode? StatusCode,
    TRes? Body,
    string? ErrorMessage = null)
{
    /// <summary>传输成功、状态码为 <c>200 OK</c> 且响应体反序列化无错误。</summary>
    public bool IsSuccess => TransportSucceeded && StatusCode == HttpStatusCode.OK && ErrorMessage is null;
}
