using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Lunarium.Bot.Archive.E2ETests.Support;

internal readonly record struct RpcResult<TRes>(
    bool IsSuccess,
    HttpStatusCode StatusCode,
    TRes Body,
    string? ErrorMessage);

internal readonly record struct HealthResult(
    bool IsSuccess,
    string? Status,
    DateTimeOffset? Timestamp,
    string? ErrorMessage);

internal sealed class ArchiveRpcClient : IDisposable
{
    private const string AuthHeaderName = "X-Internal-Token";

    private readonly HttpClient _httpClient;
    private readonly string _authToken;

    public ArchiveRpcClient(int port, string authToken)
    {
        _authToken = authToken;

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    public async Task<HealthResult> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _httpClient.GetAsync("/healthz", cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new HealthResult(false, null, null, $"HTTP {(int)response.StatusCode}: {body}");
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var status = root.TryGetProperty("Status", out var statusElement)
                ? statusElement.GetString()
                : null;
            DateTimeOffset? timestamp = root.TryGetProperty("Timestamp", out var timestampElement)
                && timestampElement.TryGetDateTimeOffset(out var parsedTimestamp)
                ? parsedTimestamp
                : null;

            return new HealthResult(true, status, timestamp, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new HealthResult(false, null, null, ex.Message);
        }
    }

    public async Task<RpcResult<TRes>> PostAsync<TReq, TRes>(
        string route,
        TReq request,
        JsonTypeInfo<TReq> requestTypeInfo,
        JsonTypeInfo<TRes> responseTypeInfo,
        string? tokenOverride = null,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(request, requestTypeInfo);

        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
        {
            CharSet = "utf-8",
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = content,
        };

        var token = tokenOverride ?? _authToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            message.Headers.TryAddWithoutValidation(AuthHeaderName, token);
        }

        try
        {
            using var response = await _httpClient.SendAsync(message, cancellationToken);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var parsed = JsonSerializer.Deserialize(body, responseTypeInfo);
                return new RpcResult<TRes>(
                    true,
                    response.StatusCode,
                    parsed!,
                    null);
            }

            return new RpcResult<TRes>(
                false,
                response.StatusCode,
                default!,
                ExtractErrorMessage(response.StatusCode, body));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new RpcResult<TRes>(
                false,
                default,
                default!,
                $"HTTP 请求失败: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private static string ExtractErrorMessage(HttpStatusCode statusCode, byte[] body)
    {
        if (body.Length == 0)
        {
            return $"HTTP {(int)statusCode}";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("Message", out var messageElement)
                && messageElement.ValueKind == JsonValueKind.String
                && messageElement.GetString() is { Length: > 0 } message)
            {
                return message;
            }
        }
        catch (JsonException)
        {
        }

        var text = Encoding.UTF8.GetString(body);
        return $"HTTP {(int)statusCode}: {text}";
    }
}
