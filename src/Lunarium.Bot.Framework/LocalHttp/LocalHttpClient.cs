using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Lunarium.Logging;

namespace Lunarium.Bot.Framework.LocalHttp;

/// <summary>
/// 配合 <see cref="LocalHttpServer"/> 使用的本机环回 HTTP 客户端（仅允许请求环回地址）。
/// <para>
/// <see cref="HttpClient.Timeout"/> 固定为无限，超时由每次请求的 linked CTS 控制，
/// 以便区分“请求超时”和“调用方主动取消”。
/// 非 2xx 响应不反序列化为成功响应体，而是自动提取错误消息填入 <see cref="RpcCallResult{TRes}.ErrorMessage"/>。
/// </para>
/// </summary>
public sealed class LocalHttpClient : IDisposable
{
    private const int MaxErrorPreviewLength = 512;

    private readonly ILogger _logger;
    private readonly LocalHttpClientOptions _options;
    private readonly Uri _baseAddress;
    private readonly HttpClient _httpClient;
    private int _disposed;

    public LocalHttpClient(ILogger logger, LocalHttpClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.BaseAddress, nameof(options.BaseAddress));

        if (!options.BaseAddress.IsAbsoluteUri)
        {
            throw new ArgumentException("BaseAddress 必须是绝对 URI。", nameof(options));
        }

        if (!string.Equals(options.BaseAddress.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(options.BaseAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("BaseAddress 仅支持 http / https。", nameof(options));
        }

        if (!options.BaseAddress.IsLoopback)
        {
            throw new ArgumentException(
                "BaseAddress 必须是本机环回地址（127.0.0.1 / ::1 / localhost），禁止向远端地址发送内部 Token。",
                nameof(options));
        }

        if (options.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.Timeout), options.Timeout, "Timeout 必须大于 0。");
        }

        if (options.MaxResponseBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.MaxResponseBytes), options.MaxResponseBytes, "MaxResponseBytes 必须大于 0。");
        }

        _logger = logger.ForContext("LocalHttpClient");
        _options = options;
        _baseAddress = NormalizeLoopback(options.BaseAddress);

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        _httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        // Linux 托管 HttpListener 会回收空闲 keep-alive 连接，本机环回建连开销极低，显式短连接避免复用死连接触发 Broken pipe。
        _httpClient.DefaultRequestHeaders.ConnectionClose = true;

        if (!string.IsNullOrWhiteSpace(options.AuthToken))
        {
            // 启动时即做严格 Header 校验，非法字符/换行在此处 fail-fast，而不是等到首次发请求才炸。
            _httpClient.DefaultRequestHeaders.Add(LocalHttpHeaders.AuthToken, options.AuthToken);
        }
    }

    /// <summary>发送 <c>POST</c>（JSON 请求体）并解析 JSON 响应。</summary>
    public async Task<RpcCallResult<TRes>> PostAsync<TReq, TRes>(
        string path,
        TReq request,
        JsonTypeInfo<TReq> requestTypeInfo,
        JsonTypeInfo<TRes> responseTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(requestTypeInfo);
        ArgumentNullException.ThrowIfNull(responseTypeInfo);

        var payload = JsonSerializer.SerializeToUtf8Bytes(request, requestTypeInfo);

        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
        {
            CharSet = "utf-8",
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, BuildUri(path))
        {
            Content = content,
        };

        return await SendAsync(message, responseTypeInfo, cancellationToken);
    }

    /// <summary>发送 <c>GET</c> 并解析 JSON 响应。</summary>
    public async Task<RpcCallResult<TRes>> GetAsync<TRes>(
        string path,
        JsonTypeInfo<TRes> responseTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(responseTypeInfo);

        using var message = new HttpRequestMessage(HttpMethod.Get, BuildUri(path));
        return await SendAsync(message, responseTypeInfo, cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _httpClient.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<RpcCallResult<TRes>> SendAsync<TRes>(
        HttpRequestMessage message,
        JsonTypeInfo<TRes> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.Timeout);

        try
        {
            using var response = await _httpClient.SendAsync(
                message, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

            var statusCode = response.StatusCode;
            var body = await ReadResponseBodyAsync(response.Content, _options.MaxResponseBytes, timeoutCts.Token);
            if (body is null)
            {
                return new RpcCallResult<TRes>(
                    true,
                    statusCode,
                    default,
                    $"响应体超过大小限制（HTTP {(int)statusCode}）");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new RpcCallResult<TRes>(
                    true,
                    statusCode,
                    default,
                    ExtractErrorMessage(statusCode, body));
            }

            if (body.Length == 0)
            {
                return new RpcCallResult<TRes>(
                    true,
                    statusCode,
                    default,
                    $"响应体为空（HTTP {(int)statusCode}）");
            }

            try
            {
                var parsed = JsonSerializer.Deserialize(body, responseTypeInfo);

                if (parsed is null && !typeof(TRes).IsValueType)
                {
                    return new RpcCallResult<TRes>(
                        true,
                        statusCode,
                        default,
                        $"响应 JSON 为 null（HTTP {(int)statusCode}）");
                }

                return new RpcCallResult<TRes>(true, statusCode, parsed);
            }
            catch (JsonException ex)
            {
                return new RpcCallResult<TRes>(
                    true,
                    statusCode,
                    default,
                    $"响应 JSON 解析失败（HTTP {(int)statusCode}）: {ex.Message}; 原文: {Preview(body)}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 调用方主动取消：向上抛出，尊重调用方的取消语义。
            throw;
        }
        catch (OperationCanceledException)
        {
            // 内部超时（含 TaskCanceledException）。
            return new RpcCallResult<TRes>(false, null, default, "请求超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _logger.Warning(
                ex, "本地 HTTP 请求失败: {Method} {Uri}", message.Method, message.RequestUri);
            return new RpcCallResult<TRes>(false, null, default, $"HTTP 请求失败: {ex.Message}");
        }
    }

    private Uri BuildUri(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var normalized = path.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        return new Uri(_baseAddress, normalized);
    }

    /// <summary>
    /// 服务端固定只监听 <c>127.0.0.1</c>，因此把 localhost / ::1 / 127.x 统一归一化到该地址，
    /// 避免 localhost 优先解析为 ::1 时连接失败。
    /// </summary>
    private static Uri NormalizeLoopback(Uri baseAddress)
    {
        if (string.Equals(baseAddress.Host, IPAddress.Loopback.ToString(), StringComparison.Ordinal))
        {
            return baseAddress;
        }

        var builder = new UriBuilder(baseAddress)
        {
            Host = IPAddress.Loopback.ToString(),
        };

        return builder.Uri;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private static async Task<byte[]?> ReadResponseBodyAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } expectedLength && expectedLength > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];

        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken);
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

    private static string ExtractErrorMessage(HttpStatusCode statusCode, byte[] body)
    {
        if (body.Length == 0)
        {
            return $"HTTP {(int)statusCode}";
        }

        try
        {
            var errorBody = JsonSerializer.Deserialize(body, LocalHttpErrorJson.Context.LocalHttpErrorBody);
            if (!string.IsNullOrWhiteSpace(errorBody.Message))
            {
                return errorBody.Message;
            }
        }
        catch (JsonException)
        {
            // 非标准错误 JSON，回退到原文预览。
        }

        return $"HTTP {(int)statusCode}: {Preview(body)}";
    }

    private static string Preview(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body);
        return text.Length <= MaxErrorPreviewLength
            ? text
            : text[..MaxErrorPreviewLength] + "…";
    }
}
