using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Lunarium.Logging;

namespace Lunarium.Bot.Framework.LocalHttp;

/// <summary>
/// 只绑定 <c>127.0.0.1</c> 的轻量 HTTP 服务端。
/// <para>
/// 路由必须先注册再启动；每个请求在独立 Task 中处理，不阻塞 Accept 循环。
/// 停机顺序：停止接收新连接 → 在途请求排空 → 中断超时 Handler → 关闭监听器。
/// </para>
/// </summary>
public sealed class LocalHttpServer : IAsyncDisposable
{
    private static readonly TimeSpan ConcurrencyWaitTimeout = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger;
    private readonly LocalHttpServerOptions _options;
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<RouteKey, Route> _routes = new(RouteKeyComparer.Instance);
    private readonly ConcurrentDictionary<string, byte> _knownPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _concurrency;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly byte[]? _authTokenBytes;
    private readonly object _lifecycleLock = new();
    private readonly object _inflightLock = new();
    private readonly TaskCompletionSource _stoppedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _inflightCount;
    private bool _acceptingRequests = true;
    private TaskCompletionSource? _drainedTcs;
    private Task? _acceptLoop;
    private int _started;
    private int _stopState;
    private int _disposed;

    public LocalHttpServer(ILogger logger, LocalHttpServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);

        if (options.Port is < 1024 or > 65535)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.Port), options.Port, "Port 必须位于 1024 到 65535 之间。");
        }

        if (options.MaxBodyBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.MaxBodyBytes), options.MaxBodyBytes, "MaxBodyBytes 必须大于 0。");
        }

        if (options.MaxConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.MaxConcurrency), options.MaxConcurrency, "MaxConcurrency 必须大于 0。");
        }

        if (options.RequestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.RequestTimeout), options.RequestTimeout, "RequestTimeout 必须大于 0。");
        }

        if (options.ShutdownDrainTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.ShutdownDrainTimeout), options.ShutdownDrainTimeout, "ShutdownDrainTimeout 不能为负数。");
        }

        if (options.MaxResponseBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.MaxResponseBytes), options.MaxResponseBytes, "MaxResponseBytes 必须大于 0。");
        }

        _logger = logger.ForContext("LocalHttpServer");
        _options = options;
        _concurrency = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);
        _authTokenBytes = string.IsNullOrWhiteSpace(options.AuthToken)
            ? null
            : Encoding.UTF8.GetBytes(options.AuthToken);

        // 固定环回地址，绝不绑定 + / 0.0.0.0。
        _listener.Prefixes.Add($"http://127.0.0.1:{options.Port}/");
    }

    /// <summary>启动监听；重复调用直接返回。</summary>
    /// <exception cref="ObjectDisposedException">服务已释放。</exception>
    /// <exception cref="InvalidOperationException">服务在启动前已被停止。</exception>
    public void Start()
    {
        ThrowIfDisposed();

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();

            if (Volatile.Read(ref _stopState) != 0)
            {
                throw new InvalidOperationException("服务已停止，不能再次启动。");
            }

            if (Volatile.Read(ref _started) != 0)
            {
                return;
            }

            if (_authTokenBytes is null)
            {
                _logger.Warning(
                    "LocalHttpServer 未配置 AuthToken，所有路由的鉴权都会被跳过；仅建议用于本机环回。");
            }

            _listener.Start();
            Volatile.Write(ref _started, 1);
            _acceptLoop = Task.Run(AcceptLoopAsync);
            _logger.Info("LocalHttpServer 已开始监听 http://127.0.0.1:{Port}/", _options.Port);
        }
    }

    /// <summary>
    /// 停止监听并等待在途请求排空；重复调用安全。
    /// <para>
    /// 首个调用方负责完整停机（其 <paramref name="cancellationToken"/> 取消后会提前结束排空并执行强制停机）；
    /// 并发的后续调用方仅等待该停机完成，取消其 token 只中断本次等待，不会影响正在进行的停机流程。
    /// </para>
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _stopState) == 2)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _stopState, 1, 0) != 0)
        {
            await _stoppedTcs.Task.WaitAsync(cancellationToken);
            return;
        }

        try
        {
            await StopCoreAsync(cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _stopState, 2);
            _stoppedTcs.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await StopAsync();
        }
        finally
        {
            CloseListener();

            // 仅在全部在途请求已排空时才释放信号量与 CTS，防止超时的在途 Handler 退出时抛 ObjectDisposedException。
            // 注意：若强制停机时仍有未退出的 Handler，这两个托管对象会留待 GC 回收；该权衡仅适用于进程退出场景。
            if (IsDrained())
            {
                _concurrency.Dispose();
                _shutdownCts.Dispose();
            }

            GC.SuppressFinalize(this);
        }
    }

    /// <summary>
    /// 注册一个 <c>POST</c> 路由；必须在 <see cref="Start"/> 之前调用。
    /// 路径匹配大小写不敏感，且会忽略非根路径的末尾 <c>/</c>。
    /// </summary>
    public void MapPost<TReq, TRes>(
        string path,
        JsonTypeInfo<TReq> requestTypeInfo,
        JsonTypeInfo<TRes> responseTypeInfo,
        Func<TReq, CancellationToken, Task<RpcResult<TRes>>> handler,
        bool requireAuth = true)
    {
        ArgumentNullException.ThrowIfNull(requestTypeInfo);
        ArgumentNullException.ThrowIfNull(responseTypeInfo);
        ArgumentNullException.ThrowIfNull(handler);

        Register(
            HttpMethod.Post.Method,
            path,
            requireAuth,
            (context, token) => HandlePostAsync(
                context, requestTypeInfo, responseTypeInfo, handler, token));
    }

    /// <summary>
    /// 注册一个 <c>GET</c> 路由；必须在 <see cref="Start"/> 之前调用。
    /// 路径匹配大小写不敏感，且会忽略非根路径的末尾 <c>/</c>。
    /// </summary>
    public void MapGet<TRes>(
        string path,
        JsonTypeInfo<TRes> responseTypeInfo,
        Func<CancellationToken, Task<RpcResult<TRes>>> handler,
        bool requireAuth = true)
    {
        ArgumentNullException.ThrowIfNull(responseTypeInfo);
        ArgumentNullException.ThrowIfNull(handler);

        Register(
            HttpMethod.Get.Method,
            path,
            requireAuth,
            (context, token) => HandleGetAsync(context, responseTypeInfo, handler, token));
    }

    private void Register(
        string method,
        string path,
        bool requireAuth,
        Func<HttpListenerContext, CancellationToken, Task> handler)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();

            if (Volatile.Read(ref _started) != 0)
            {
                throw new InvalidOperationException("服务已启动，不能再注册路由。");
            }

            var normalizedPath = NormalizePath(path);
            var key = new RouteKey(method, normalizedPath);

            if (!_routes.TryAdd(key, new Route(requireAuth, handler)))
            {
                throw new InvalidOperationException($"路由已注册: {method} {normalizedPath}");
            }

            _knownPaths.TryAdd(normalizedPath, 0);
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        // 与 Start() 共用 _lifecycleLock 串行化状态切换：
        // 若 Start() 正在执行会等它完成；若尚未启动则后续 Start() 拿到锁后看到 _stopState != 0 直接拒绝。
        bool wasStarted;
        Task? acceptLoop;

        lock (_lifecycleLock)
        {
            wasStarted = Volatile.Read(ref _started) != 0;
            acceptLoop = _acceptLoop;
        }

        // 先停止派发新请求（Accept 循环随后拿到的新连接会被直接中止）。
        // 注意：HttpListener.Stop() 会截断在途响应流（客户端收到 200 + 空 body），
        // 因此必须真正排空后再调用它。
        StopAcceptingInflight();

        if (wasStarted)
        {
            await WaitForDrainAsync(cancellationToken);
        }

        // 排空超时：中断仍不响应的 Handler。
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (wasStarted)
        {
            try
            {
                _listener.Stop();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        if (acceptLoop is not null)
        {
            try
            {
                await acceptLoop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException ex)
            {
                _logger.Error(ex, "Accept 循环异常退出");
            }
        }

        CloseListener();

        if (wasStarted)
        {
            _logger.Info("LocalHttpServer 已停止监听 http://127.0.0.1:{Port}/", _options.Port);
        }
    }

    private async Task WaitForDrainAsync(CancellationToken cancellationToken)
    {
        if (_options.ShutdownDrainTimeout == TimeSpan.Zero)
        {
            return;
        }

        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drainCts.CancelAfter(_options.ShutdownDrainTimeout);

        try
        {
            await GetDrainedTask().WaitAsync(drainCts.Token);
        }
        catch (OperationCanceledException)
        {
            // 排空超时或调用方取消：交给后续硬取消处理。
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!IsStopping())
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (HttpListenerException) when (IsStopping())
            {
                return;
            }
            catch (ObjectDisposedException) when (IsStopping())
            {
                return;
            }
            catch (InvalidOperationException) when (IsStopping())
            {
                return;
            }
            catch (HttpListenerException ex)
            {
                _logger.Error(ex, "接受本地 HTTP 请求失败");
                continue;
            }
            catch (ObjectDisposedException ex)
            {
                _logger.Error(ex, "接受本地 HTTP 请求失败");
                continue;
            }
            catch (InvalidOperationException ex)
            {
                _logger.Error(ex, "接受本地 HTTP 请求失败");
                continue;
            }

            if (!TryBeginInflight())
            {
                // 已进入停机流程：不再处理新拿到的连接。
                try
                {
                    context.Response.Abort();
                }
                catch (HttpListenerException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }

                continue;
            }

            _ = Task.Run(() => ProcessRequestWithCleanupAsync(context));
        }
    }

    private async Task ProcessRequestWithCleanupAsync(HttpListenerContext context)
    {
        try
        {
            await ProcessRequestAsync(context);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理本地 HTTP 请求时发生未捕获异常");
            await WriteErrorAsync(context, HttpStatusCode.InternalServerError, "服务内部错误");
        }
        finally
        {
            EndInflight();
        }
    }

    private async Task ProcessRequestAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var method = request.HttpMethod.Trim().ToUpperInvariant();
        var path = NormalizePath(request.Url?.AbsolutePath);

        if (!_routes.TryGetValue(new RouteKey(method, path), out var route))
        {
            if (_knownPaths.ContainsKey(path))
            {
                await WriteErrorAsync(context, HttpStatusCode.MethodNotAllowed, "不支持的 HTTP 方法");
            }
            else
            {
                await WriteErrorAsync(context, HttpStatusCode.NotFound, "接口不存在");
            }

            return;
        }

        // 鉴权在读取 Body 之前完成。
        if (route.RequireAuth
            && _authTokenBytes is { } expectedToken
            && !IsAuthorized(request, expectedToken))
        {
            await WriteErrorAsync(context, HttpStatusCode.Unauthorized, "鉴权失败");
            return;
        }

        bool acquired;
        try
        {
            acquired = await _concurrency.WaitAsync(ConcurrencyWaitTimeout, _shutdownCts.Token);
        }
        catch (OperationCanceledException)
        {
            await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable, "服务正在关闭");
            return;
        }

        if (!acquired)
        {
            await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable, "服务繁忙，请稍后重试");
            return;
        }

        try
        {
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            requestCts.CancelAfter(_options.RequestTimeout);

            try
            {
                await route.HandleAsync(context, requestCts.Token);
            }
            catch (OperationCanceledException) when (requestCts.IsCancellationRequested)
            {
                if (_shutdownCts.IsCancellationRequested)
                {
                    await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable, "服务正在关闭");
                }
                else
                {
                    await WriteErrorAsync(context, HttpStatusCode.GatewayTimeout, "请求处理超时");
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "执行本地 HTTP 接口失败: {Method} {Path}", method, path);
                await WriteErrorAsync(context, HttpStatusCode.InternalServerError, "服务内部错误");
            }
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private async Task HandlePostAsync<TReq, TRes>(
        HttpListenerContext context,
        JsonTypeInfo<TReq> requestTypeInfo,
        JsonTypeInfo<TRes> responseTypeInfo,
        Func<TReq, CancellationToken, Task<RpcResult<TRes>>> handler,
        CancellationToken token)
    {
        var request = context.Request;

        if (request.ContentLength64 > _options.MaxBodyBytes)
        {
            await WriteErrorAsync(context, HttpStatusCode.RequestEntityTooLarge, "请求体超过大小限制");
            return;
        }

        var body = await ReadBodyAsync(request.InputStream, _options.MaxBodyBytes, token);
        if (body is null)
        {
            await WriteErrorAsync(context, HttpStatusCode.RequestEntityTooLarge, "请求体超过大小限制");
            return;
        }

        TReq? requestBody;
        try
        {
            requestBody = JsonSerializer.Deserialize(body, requestTypeInfo);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, HttpStatusCode.BadRequest, "请求 JSON 格式无效");
            return;
        }

        if (requestBody is null && !typeof(TReq).IsValueType)
        {
            await WriteErrorAsync(context, HttpStatusCode.BadRequest, "请求 JSON 格式无效");
            return;
        }

        var result = await handler(requestBody!, token);
        await WriteRpcResultAsync(context, responseTypeInfo, result);
    }

    private static async Task<byte[]?> ReadBodyAsync(Stream input, int maxBytes, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];

        while (true)
        {
            var read = await input.ReadAsync(chunk.AsMemory(), token);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private async Task HandleGetAsync<TRes>(
        HttpListenerContext context,
        JsonTypeInfo<TRes> responseTypeInfo,
        Func<CancellationToken, Task<RpcResult<TRes>>> handler,
        CancellationToken token)
    {
        var result = await handler(token);
        await WriteRpcResultAsync(context, responseTypeInfo, result);
    }

    private async Task WriteRpcResultAsync<TRes>(
        HttpListenerContext context,
        JsonTypeInfo<TRes> responseTypeInfo,
        RpcResult<TRes> result)
    {
        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(result.Body, responseTypeInfo);
        }
        catch (JsonException ex)
        {
            _logger.Error(ex, "序列化本地 HTTP 响应失败: {Path}", context.Request.Url?.AbsolutePath);
            await WriteErrorAsync(context, HttpStatusCode.InternalServerError, "服务内部错误");
            return;
        }

        if (bytes.Length > _options.MaxResponseBytes)
        {
            _logger.Error(
                "本地 HTTP 响应超过大小限制: {Path} {Length} > {MaxBytes}",
                context.Request.Url?.AbsolutePath, bytes.Length, _options.MaxResponseBytes);
            await WriteErrorAsync(context, HttpStatusCode.InternalServerError, "响应体超过大小限制");
            return;
        }

        await WriteJsonAsync(context, result.StatusCode, bytes);
    }

    private async Task WriteErrorAsync(
        HttpListenerContext context,
        HttpStatusCode statusCode,
        string message)
    {
        var typeInfo = _options.UseCamelCaseErrorBody
            ? LocalHttpErrorJson.CamelCaseContext.LocalHttpErrorBody
            : LocalHttpErrorJson.Context.LocalHttpErrorBody;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new LocalHttpErrorBody(message),
            typeInfo);

        await WriteJsonAsync(context, statusCode, bytes);
    }

    private async Task WriteJsonAsync(
        HttpListenerContext context,
        HttpStatusCode statusCode,
        byte[] bytes)
    {
        var response = context.Response;
        try
        {
            response.KeepAlive = false;
            response.StatusCode = (int)statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpListenerException
                                       or IOException
                                       or ObjectDisposedException
                                       or InvalidOperationException)
        {
            _logger.Warning(
                ex, "写入本地 HTTP 响应失败（客户端可能已断开）: {Path}", context.Request.Url?.AbsolutePath);
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (HttpListenerException)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private static bool IsAuthorized(HttpListenerRequest request, byte[] expectedToken)
    {
        var provided = request.Headers[LocalHttpHeaders.AuthToken];
        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedToken);
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        var normalized = path.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        if (normalized.Length > 1)
        {
            normalized = normalized.TrimEnd('/');
            if (normalized.Length == 0)
            {
                normalized = "/";
            }
        }

        return normalized;
    }

    private bool TryBeginInflight()
    {
        lock (_inflightLock)
        {
            if (!_acceptingRequests)
            {
                return false;
            }

            _inflightCount++;
            if (_inflightCount == 1)
            {
                _drainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return true;
        }
    }

    private void EndInflight()
    {
        TaskCompletionSource? drained = null;

        lock (_inflightLock)
        {
            _inflightCount--;
            if (_inflightCount == 0)
            {
                drained = _drainedTcs;
            }
        }

        drained?.TrySetResult();
    }

    private Task GetDrainedTask()
    {
        lock (_inflightLock)
        {
            return _inflightCount == 0 ? Task.CompletedTask : _drainedTcs!.Task;
        }
    }

    private bool IsDrained()
    {
        lock (_inflightLock)
        {
            return _inflightCount == 0;
        }
    }

    private void StopAcceptingInflight()
    {
        lock (_inflightLock)
        {
            _acceptingRequests = false;
        }
    }

    private bool IsStopping()
    {
        return Volatile.Read(ref _stopState) != 0 || _shutdownCts.IsCancellationRequested;
    }

    private void CloseListener()
    {
        try
        {
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private readonly record struct RouteKey(string Method, string Path);

    private sealed class RouteKeyComparer : IEqualityComparer<RouteKey>
    {
        public static readonly RouteKeyComparer Instance = new();

        public bool Equals(RouteKey x, RouteKey y)
        {
            return string.Equals(x.Method, y.Method, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(RouteKey obj)
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Method),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path));
        }
    }

    private sealed class Route(
        bool requireAuth,
        Func<HttpListenerContext, CancellationToken, Task> handleAsync)
    {
        public bool RequireAuth { get; } = requireAuth;

        public Func<HttpListenerContext, CancellationToken, Task> HandleAsync { get; } = handleAsync;
    }
}
