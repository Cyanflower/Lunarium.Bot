namespace Lunarium.Bot.Framework.LocalHttp;

/// <summary>本机环回 HTTP 协议使用的请求头名称。</summary>
public static class LocalHttpHeaders
{
    /// <summary>内部鉴权 Token 请求头。</summary>
    public const string AuthToken = "X-Internal-Token";
}

/// <summary>
/// <see cref="LocalHttpServer"/> 的启动配置。
/// </summary>
public sealed class LocalHttpServerOptions
{
    /// <summary>监听端口，必须位于 1024–65535。</summary>
    public int Port { get; init; }

    /// <summary>
    /// 内部鉴权 Token。为空或空白时不校验请求头，并在启动时记录一条 Warning；
    /// 非空时强制校验 <see cref="LocalHttpHeaders.AuthToken"/>。
    /// </summary>
    public string? AuthToken { get; init; }

    /// <summary>请求体上限（字节），必须大于 0。</summary>
    public int MaxBodyBytes { get; init; } = 64 * 1024;

    /// <summary>同时处理的请求数上限，必须大于 0。</summary>
    public int MaxConcurrency { get; init; } = 16;

    /// <summary>单个请求的处理超时，必须大于 <see cref="TimeSpan.Zero"/>。</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>停机时等待在途请求排空的最长时间，不能为负数。</summary>
    public TimeSpan ShutdownDrainTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>响应体上限（字节），必须大于 0；序列化后超限返回 500。</summary>
    public int MaxResponseBytes { get; init; } = 1024 * 1024;

    /// <summary>是否将框架内置错误响应体（如 400/401/404/503）的字段名输出为 camelCase（<c>{"message":"..."}</c>）；默认 <see langword="false"/>（<c>{"Message":"..."}</c>）以兼容既有内部协议。</summary>
    public bool UseCamelCaseErrorBody { get; init; }
}

/// <summary>
/// <see cref="LocalHttpClient"/> 的连接配置（仅用于本机环回调用）。
/// </summary>
public sealed class LocalHttpClientOptions
{
    /// <summary>
    /// 服务端基地址，必须是本机环回地址（127.0.0.1 / ::1 / localhost）的绝对 http/https URI。
    /// 非 127.0.0.1 的环回地址会统一归一化为 127.0.0.1，与服务端实际监听地址保持一致。
    /// </summary>
    public required Uri BaseAddress { get; init; }

    /// <summary>内部鉴权 Token；非空时自动附加 <see cref="LocalHttpHeaders.AuthToken"/> 请求头。</summary>
    public string? AuthToken { get; init; }

    /// <summary>单次请求超时，必须大于 <see cref="TimeSpan.Zero"/>。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>响应体上限（字节），必须大于 0；默认 1 MB。</summary>
    public int MaxResponseBytes { get; init; } = 1024 * 1024;
}
