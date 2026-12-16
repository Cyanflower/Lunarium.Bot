using System.Net;
using System.Text;
using System.Text.Json;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.AI.Tests;

public sealed class DeepSeekResponsesClientTests
{
    [Fact]
    public async Task PlainTextCompletion_PreservesBaseUrlPathWithoutTrailingSlash_AndWireFields()
    {
        Uri? capturedUri = null;
        string? capturedAuth = null;
        string? capturedBody = null;

        var handler = new CaptureHandler((req, body) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = body;

            return OkJson("""
                {
                  "id": "resp_txt_1",
                  "model": "deepseek-v4-pro",
                  "status": "completed",
                  "output": [
                    {
                      "type": "message",
                      "role": "assistant",
                      "content": [
                        { "type": "output_text", "text": "第一段" },
                        { "type": "output_text", "text": "第二段" }
                      ]
                    }
                  ],
                  "usage": {
                    "input_tokens": 30,
                    "output_tokens": 12,
                    "input_tokens_details": { "cached_tokens": 10 },
                    "output_tokens_details": { "reasoning_tokens": 4 }
                  }
                }
                """);
        });

        await using var provider = BuildProvider(handler, baseUrl: "https://proxy.example.com/v1");
        var client = provider.GetRequiredService<IAiClient>();

        var completion = await client.CompleteAsync(new AiCompletionRequest
        {
            Instructions = "保持客观",
            Input = "你好",
            Model = "deepseek-v4-pro",
            Effort = AiReasoningEffort.High,
            MaxOutputTokens = 512,
            Temperature = 0.3,
        });

        Assert.Equal("https://proxy.example.com/v1/responses", capturedUri?.ToString());
        Assert.Equal("Bearer test-key-xyz", capturedAuth);
        Assert.Equal("第一段第二段", completion.Text);
        Assert.Null(completion.Structured);
        Assert.Equal(AiFinishReason.Completed, completion.FinishReason);
        Assert.Equal("deepseek-v4-pro", completion.Model);
        Assert.Equal("resp_txt_1", completion.ResponseId);
        Assert.Equal(42, completion.Usage.TotalTokens);

        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("deepseek-v4-pro", root.GetProperty("model").GetString());
        Assert.Equal("保持客观", root.GetProperty("instructions").GetString());
        Assert.Equal("high", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal("text", root.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        Assert.Equal(512, root.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal(0.3, root.GetProperty("temperature").GetDouble(), 2);
    }

    [Fact]
    public async Task CompleteAsAsync_StripsMarkdownCodeFence()
    {
        var handler = new CaptureHandler((_, _) => OkJson("""
            {
              "id": "resp_fence",
              "model": "deepseek-flash",
              "status": "completed",
              "output": [
                {
                  "type": "message",
                  "role": "assistant",
                  "content": [
                    { "type": "output_text", "text": "```json\n{\"Decision\":\"Dismiss\",\"Reason\":\"正常互动\"}\n```" }
                  ]
                }
              ],
              "usage": { "input_tokens": 20, "output_tokens": 10 }
            }
            """));

        await using var provider = BuildProvider(handler);
        var client = provider.GetRequiredService<IAiClient>();

        var verdict = await client.CompleteAsAsync(
            new AiCompletionRequest { Input = "check" },
            AgentTestJsonContext.Default.VerdictOutput);

        Assert.Equal("Dismiss", verdict.Decision);
        Assert.Equal("正常互动", verdict.Reason);
    }

    [Theory]
    [InlineData("max_output_tokens")]
    [InlineData("content_filter")]
    public async Task CompleteAsAsync_IncompleteOutput_ThrowsAiResponseFormatException(string incompleteReason)
    {
        var handler = new CaptureHandler((_, _) => OkJson($$"""
            {
              "id": "resp_inc",
              "status": "incomplete",
              "incomplete_details": { "reason": "{{incompleteReason}}" },
              "output": [
                {
                  "type": "message",
                  "role": "assistant",
                  "content": [{ "type": "output_text", "text": "{\"Decision\":\"Esc" }]
                }
              ],
              "usage": { "input_tokens": 20, "output_tokens": 10 }
            }
            """));

        await using var provider = BuildProvider(handler);
        var client = provider.GetRequiredService<IAiClient>();

        await Assert.ThrowsAsync<AiResponseFormatException>(() =>
            client.CompleteAsAsync(
                new AiCompletionRequest { Input = "check" },
                AgentTestJsonContext.Default.VerdictOutput));
    }

    [Fact]
    public async Task LocalValidation_RejectsInvalidInputs_WithoutSendingHttp()
    {
        var httpCalls = 0;
        var handler = new CaptureHandler((_, _) =>
        {
            httpCalls++;
            return OkJson("{}");
        });

        await using var provider = BuildProvider(handler, maxInputChars: 10);
        var client = provider.GetRequiredService<IAiClient>();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CompleteAsync(new AiCompletionRequest { Input = "   " }));

        await Assert.ThrowsAsync<AiInputTooLargeException>(() =>
            client.CompleteAsync(new AiCompletionRequest { Input = new string('a', 11) }));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.CompleteAsync(new AiCompletionRequest { Input = "ok", MaxOutputTokens = 0 }));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.CompleteAsync(new AiCompletionRequest { Input = "ok", Temperature = 2.5 }));

        Assert.Equal(0, httpCalls);
    }

    private static ServiceProvider BuildProvider(
        CaptureHandler handler,
        string baseUrl = "https://api.deepseek.com",
        int maxInputChars = 200_000)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger>(_ => new LoggerBuilder().SetLoggerName($"ClientTest-{Guid.NewGuid():N}").Build());
        services.AddLunariumAi(o =>
        {
            o.BaseUrl = new Uri(baseUrl);
            o.ApiKey = "test-key-xyz";
            o.ApiKeyEnvironmentVariable = "LUNARIUM_TEST_UNSET";
            o.MaxRetries = 0;
            o.MaxInputCharacters = maxInputChars;
        });
        services.AddHttpClient(ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage OkJson(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class CaptureHandler(Func<HttpRequestMessage, string, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return fn(request, body);
        }
    }
}
