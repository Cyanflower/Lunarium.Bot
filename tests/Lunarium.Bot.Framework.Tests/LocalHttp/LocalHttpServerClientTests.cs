using System.Net;
using System.Text;

using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Framework.Tests.TestSupport;

namespace Lunarium.Bot.Framework.Tests.LocalHttp;

public sealed class LocalHttpServerClientTests
{
    private const string Token = "test-token";

    [Fact]
    public async Task Post_RoundTripsJsonAndNormalizesPath()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.MapPost(
            "/Echo/",
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse,
            (request, _) => Task.FromResult(
                RpcResult<EchoResponse>.Ok(new EchoResponse { Message = request.Message })));
        server.Start();

        using var client = CreateClient(port);
        var result = await client.PostAsync(
            "/echo",
            new EchoRequest { Message = "hello" },
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse);

        Assert.True(result.IsSuccess);
        Assert.Equal("hello", result.Body!.Message);
    }

    [Fact]
    public async Task Get_ReturnsJson()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.MapGet(
            "/health",
            TestJsonContext.Default.EchoResponse,
            _ => Task.FromResult(
                RpcResult<EchoResponse>.Ok(new EchoResponse { Message = "ok" })));
        server.Start();

        using var client = CreateClient(port);
        var result = await client.GetAsync("/health", TestJsonContext.Default.EchoResponse);

        Assert.True(result.IsSuccess);
        Assert.Equal("ok", result.Body!.Message);
    }

    [Fact]
    public async Task Auth_RejectsMissingToken()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.MapGet(
            "/health",
            TestJsonContext.Default.EchoResponse,
            _ => Task.FromResult(RpcResult<EchoResponse>.Ok(new EchoResponse())));
        server.Start();

        using var client = CreateClient(port, token: null);
        var result = await client.GetAsync("/health", TestJsonContext.Default.EchoResponse);

        Assert.True(result.TransportSucceeded);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode!.Value);
        Assert.Equal("鉴权失败", result.ErrorMessage);
        Assert.Null(result.Body);
    }

    [Fact]
    public async Task UnknownPath_ReturnsNotFound()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.Start();

        using var client = CreateClient(port);
        var result = await client.GetAsync("/missing", TestJsonContext.Default.EchoResponse);

        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode!.Value);
        Assert.Equal("接口不存在", result.ErrorMessage);
    }

    [Fact]
    public async Task WrongMethod_ReturnsMethodNotAllowed()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.MapPost(
            "/only-post",
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse,
            (_, _) => Task.FromResult(RpcResult<EchoResponse>.Ok(new EchoResponse())));
        server.Start();

        using var client = CreateClient(port);
        var result = await client.GetAsync("/only-post", TestJsonContext.Default.EchoResponse);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, result.StatusCode!.Value);
        Assert.Equal("不支持的 HTTP 方法", result.ErrorMessage);
    }

    [Fact]
    public async Task InvalidJson_ReturnsBadRequest()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.MapPost(
            "/echo",
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse,
            (_, _) => Task.FromResult(RpcResult<EchoResponse>.Ok(new EchoResponse())));
        server.Start();

        using var http = CreateRawClient(port);
        using var content = new StringContent("{", Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/echo", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("请求 JSON 格式无效", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OversizedBody_ReturnsRequestEntityTooLarge()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port, maxBodyBytes: 32);
        server.MapPost(
            "/echo",
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse,
            (_, _) => Task.FromResult(RpcResult<EchoResponse>.Ok(new EchoResponse())));
        server.Start();

        using var http = CreateRawClient(port);
        using var content = new StringContent(new string('x', 128), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/echo", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task HandlerException_ReturnsInternalServerError()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.MapPost(
            "/boom",
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse,
            (_, _) => throw new InvalidOperationException("boom"));
        server.Start();

        using var client = CreateClient(port);
        var result = await client.PostAsync(
            "/boom",
            new EchoRequest(),
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse);

        Assert.Equal(HttpStatusCode.InternalServerError, result.StatusCode!.Value);
        Assert.Equal("服务内部错误", result.ErrorMessage);
    }

    [Fact]
    public async Task RequestTimeout_ReturnsGatewayTimeout()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port, requestTimeout: TimeSpan.FromMilliseconds(100));
        server.MapPost(
            "/slow",
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse,
            async (_, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                return RpcResult<EchoResponse>.Ok(new EchoResponse());
            });
        server.Start();

        using var client = CreateClient(port);
        var result = await client.PostAsync(
            "/slow",
            new EchoRequest(),
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse);

        Assert.Equal(HttpStatusCode.GatewayTimeout, result.StatusCode!.Value);
        Assert.Equal("请求处理超时", result.ErrorMessage);
    }

    [Fact]
    public async Task ClientTimeout_ReturnsTimeoutError()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.MapPost(
            "/slow",
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse,
            async (_, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                return RpcResult<EchoResponse>.Ok(new EchoResponse());
            });
        server.Start();

        using var client = CreateClient(port, timeout: TimeSpan.FromMilliseconds(100));
        var result = await client.PostAsync(
            "/slow",
            new EchoRequest(),
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse);

        Assert.False(result.TransportSucceeded);
        Assert.Null(result.StatusCode);
        Assert.Equal("请求超时", result.ErrorMessage);
    }

    [Fact]
    public async Task ClientAndServer_UseShortConnectionsAndSucceedAcrossConcurrentAndSequentialCalls()
    {
        var port = TestPorts.GetFreeLoopbackPort();
        await using var server = CreateServer(port);
        server.MapPost(
            "/echo",
            TestJsonContext.Default.EchoRequest,
            TestJsonContext.Default.EchoResponse,
            (req, _) => Task.FromResult(RpcResult<EchoResponse>.Ok(new EchoResponse { Message = req.Message })));
        server.Start();

        using var client = CreateClient(port);

        // 并发请求后再串行请求，验证短连接模式下无复用死连接错误
        var concurrentTasks = Enumerable.Range(0, 6)
            .Select(i => client.PostAsync(
                "/echo",
                new EchoRequest { Message = $"c-{i}" },
                TestJsonContext.Default.EchoRequest,
                TestJsonContext.Default.EchoResponse))
            .ToArray();

        var concurrentResults = await Task.WhenAll(concurrentTasks);
        Assert.All(concurrentResults, r => Assert.True(r.IsSuccess));

        for (var i = 0; i < 4; i++)
        {
            var seq = await client.PostAsync(
                "/echo",
                new EchoRequest { Message = $"s-{i}" },
                TestJsonContext.Default.EchoRequest,
                TestJsonContext.Default.EchoResponse);
            Assert.True(seq.IsSuccess);
            Assert.Equal($"s-{i}", seq.Body!.Message);
        }

        // 原始 HttpClient 校验服务端响应包含 Connection: close
        using var rawClient = CreateRawClient(port);
        using var rawResponse = await rawClient.PostAsync(
            "/echo",
            new StringContent("""{"Message":"raw"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, rawResponse.StatusCode);
        Assert.True(rawResponse.Headers.ConnectionClose);
    }

    [Fact]
    public void Client_RejectsNonLoopbackAddress()
    {
        Assert.Throws<ArgumentException>(() => new LocalHttpClient(
            TestLoggers.Create(),
            new LocalHttpClientOptions { BaseAddress = new Uri("http://example.com/") }));
    }

    [Fact]
    public void Server_RejectsPrivilegedPort()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalHttpServer(
            TestLoggers.Create(),
            new LocalHttpServerOptions { Port = 80 }));
    }

    private static LocalHttpServer CreateServer(
        int port,
        int maxBodyBytes = 64 * 1024,
        TimeSpan? requestTimeout = null)
    {
        return new LocalHttpServer(
            TestLoggers.Create(),
            new LocalHttpServerOptions
            {
                Port = port,
                AuthToken = Token,
                MaxBodyBytes = maxBodyBytes,
                RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30),
            });
    }

    private static LocalHttpClient CreateClient(
        int port,
        string? token = Token,
        TimeSpan? timeout = null)
    {
        return new LocalHttpClient(
            TestLoggers.Create(),
            new LocalHttpClientOptions
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                AuthToken = token,
                Timeout = timeout ?? TimeSpan.FromSeconds(30),
            });
    }

    private static HttpClient CreateRawClient(int port)
    {
        var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
        };
        client.DefaultRequestHeaders.Add(LocalHttpHeaders.AuthToken, Token);
        return client;
    }
}
