using System.Net;
using System.Text;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.AI.Tests;

public sealed class AiErrorMapperAndRetryTests
{
    [Fact]
    public async Task NonRetryableHttpErrors_MapToTypedExceptions_AndDoNotRetry()
    {
        var cases = new (HttpStatusCode Status, string Body, Type ExpectedType)[]
        {
            (HttpStatusCode.Unauthorized, """{"error":{"message":"invalid key"}}""", typeof(AiAuthenticationException)),
            (HttpStatusCode.PaymentRequired, """{"error":{"message":"insufficient balance"}}""", typeof(AiInsufficientBalanceException)),
            (HttpStatusCode.BadRequest, """{"error":{"message":"This model's maximum context length is 128000 tokens."}}""", typeof(AiContextOverflowException)),
            (HttpStatusCode.BadRequest, """{"error":{"message":"invalid parameter"}}""", typeof(AiInvalidRequestException)),
            (HttpStatusCode.UnprocessableEntity, """{"error":{"message":"unprocessable"}}""", typeof(AiInvalidRequestException)),
        };

        foreach (var (status, body, expectedType) in cases)
        {
            var calls = 0;
            var handler = new StubHandler((_, _) =>
            {
                calls++;
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
            });

            await using var provider = BuildProvider(handler, maxRetries: 2);
            var client = provider.GetRequiredService<IAiClient>();

            var ex = await Assert.ThrowsAsync(expectedType, () =>
                client.CompleteAsync(new AiCompletionRequest { Input = "hi" }));

            var aiEx = Assert.IsAssignableFrom<AiException>(ex);
            Assert.Equal((int)status, aiEx.StatusCode);
            Assert.False(aiEx.IsRetryable);
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public async Task Transient5xxAndNetworkErrors_RetryAndSucceedOnLaterAttempt()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"error":{"message":"overloaded"}}""", Encoding.UTF8, "application/json"),
                };
            }

            if (calls == 2)
            {
                throw new HttpRequestException("transient socket drop");
            }

            return OkJson("""
                {
                  "id": "resp_ok",
                  "model": "deepseek-flash",
                  "status": "completed",
                  "output": [
                    {
                      "type": "message",
                      "role": "assistant",
                      "content": [{ "type": "output_text", "text": "recovered" }]
                    }
                  ],
                  "usage": { "input_tokens": 10, "output_tokens": 2 }
                }
                """);
        });

        await using var provider = BuildProvider(handler, maxRetries: 2);
        var client = provider.GetRequiredService<IAiClient>();

        var completion = await client.CompleteAsync(new AiCompletionRequest { Input = "ping" });
        Assert.Equal("recovered", completion.Text);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task RateLimit429_AndRequestTimeout_ExhaustRetriesAndThrowTypedException()
    {
        // 1. 429 耗尽重试 -> AiRateLimitedException
        var rateCalls = 0;
        var rateHandler = new StubHandler((_, _) =>
        {
            rateCalls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"rate limit"}}""", Encoding.UTF8, "application/json"),
            };
        });

        await using (var p1 = BuildProvider(rateHandler, maxRetries: 2))
        {
            var client = p1.GetRequiredService<IAiClient>();
            var ex = await Assert.ThrowsAsync<AiRateLimitedException>(() =>
                client.CompleteAsync(new AiCompletionRequest { Input = "hi" }));
            Assert.Equal(429, ex.StatusCode);
            Assert.True(ex.IsRetryable);
            Assert.Equal(3, rateCalls); // 1 次首次 + 2 次重试
        }

        // 2. 单次请求超时耗尽 -> AiTransientException
        var timeoutCalls = 0;
        var timeoutHandler = new StubHandler(async (_, ct) =>
        {
            timeoutCalls++;
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return OkJson("{}");
        });

        await using var p2 = BuildProvider(timeoutHandler, maxRetries: 1, requestTimeoutMs: 80);
        var c2 = p2.GetRequiredService<IAiClient>();
        await Assert.ThrowsAsync<AiTransientException>(() =>
            c2.CompleteAsync(new AiCompletionRequest { Input = "hi" }));
        Assert.Equal(2, timeoutCalls);
    }

    [Fact]
    public async Task FailedStatus_AndMalformedOrEmptyJson_ThrowExpectedAiExceptions()
    {
        // 1. status == "failed" -> AiRequestFailedException
        var failedHandler = new StubHandler((_, _) => OkJson("""
            {
              "id": "resp_fail",
              "status": "failed",
              "error": { "code": "server_error", "message": "backend exploded" }
            }
            """));

        await using (var p1 = BuildProvider(failedHandler, maxRetries: 0))
        {
            var client = p1.GetRequiredService<IAiClient>();
            var ex = await Assert.ThrowsAsync<AiRequestFailedException>(() =>
                client.CompleteAsync(new AiCompletionRequest { Input = "hi" }));
            Assert.Equal("server_error", ex.Code);
            Assert.Contains("backend exploded", ex.Message);
        }

        // 2. 非法 JSON 响应体 -> AiResponseFormatException
        var badJsonHandler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not-json", Encoding.UTF8, "application/json"),
        });

        await using (var p2 = BuildProvider(badJsonHandler, maxRetries: 0))
        {
            var client = p2.GetRequiredService<IAiClient>();
            await Assert.ThrowsAsync<AiResponseFormatException>(() =>
                client.CompleteAsync(new AiCompletionRequest { Input = "hi" }));
        }
    }

    private static ServiceProvider BuildProvider(StubHandler handler, int maxRetries, int requestTimeoutMs = 5000)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger>(_ => new LoggerBuilder().SetLoggerName($"ErrTest-{Guid.NewGuid():N}").Build());
        services.AddLunariumAi(o =>
        {
            o.ApiKey = "test-key";
            o.ApiKeyEnvironmentVariable = "LUNARIUM_TEST_UNSET";
            o.MaxRetries = maxRetries;
            o.RetryBaseDelay = TimeSpan.FromMilliseconds(5);
            o.RequestTimeout = TimeSpan.FromMilliseconds(requestTimeoutMs);
        });
        services.AddHttpClient(ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage OkJson(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> fn)
            : this((req, ct) => Task.FromResult(fn(req, ct)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
        {
            _fn = fn;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _fn(request, cancellationToken);
    }
}
