using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.AI.Tests;

public sealed record LookupArgs(string Query, int Limit);

public sealed record VerdictOutput(string Decision, string Reason);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(LookupArgs))]
[JsonSerializable(typeof(VerdictOutput))]
internal sealed partial class AgentTestJsonContext : JsonSerializerContext;

public sealed class DeepSeekAgentRunnerTests
{
    [Fact]
    public async Task SingleTurn_IAiClient_CompleteAsAsync_StillWorksAfterTransportRefactor()
    {
        var handler = new StubHttpHandler(
            (_, _) => OkJson("""
                {
                  "id": "resp_1",
                  "model": "deepseek-flash",
                  "status": "completed",
                  "output": [
                    {
                      "type": "message",
                      "role": "assistant",
                      "status": "completed",
                      "content": [
                        { "type": "output_text", "text": "{\"Decision\":\"Escalate\",\"Reason\":\"连续刷屏\"}" }
                      ]
                    }
                  ],
                  "usage": {
                    "input_tokens": 100,
                    "output_tokens": 20,
                    "total_tokens": 120,
                    "input_tokens_details": { "cached_tokens": 80 },
                    "output_tokens_details": { "reasoning_tokens": 0 }
                  }
                }
                """));

        await using var provider = BuildProvider(handler, apiKey: "test-key");
        var client = provider.GetRequiredService<IAiClient>();

        var result = await client.CompleteAsAsync(
            new AiCompletionRequest
            {
                Instructions = "sys",
                Input = "check this",
            },
            AgentTestJsonContext.Default.VerdictOutput);

        Assert.Equal("Escalate", result.Decision);
        Assert.Equal("连续刷屏", result.Reason);
        Assert.Single(handler.RecordedBodies);
    }

    [Fact]
    public async Task MultiTurn_EchoesReasoningAndFunctionCallsAndOutputs_InOrder()
    {
        var turn = 0;
        var handler = new StubHttpHandler((body, _) =>
        {
            turn++;
            if (turn == 1)
            {
                return OkJson("""
                    {
                      "id": "resp_t1",
                      "model": "deepseek-flash",
                      "status": "completed",
                      "output": [
                        {
                          "type": "reasoning",
                          "id": "rs_1",
                          "status": "completed",
                          "content": [
                            { "type": "reasoning_text", "text": "先查帖子上下文确认是否有人插话。" }
                          ]
                        },
                        {
                          "type": "function_call",
                          "id": "fc_item_1",
                          "status": "completed",
                          "call_id": "call_abc",
                          "name": "lookup_context",
                          "arguments": "{\"Query\":\"thread-42\",\"Limit\":10}"
                        }
                      ],
                      "usage": {
                        "input_tokens": 200,
                        "output_tokens": 45,
                        "total_tokens": 245,
                        "input_tokens_details": { "cached_tokens": 150 },
                        "output_tokens_details": { "reasoning_tokens": 20 }
                      }
                    }
                    """);
            }

            return OkJson("""
                {
                  "id": "resp_t2",
                  "model": "deepseek-flash",
                  "status": "completed",
                  "output": [
                    {
                      "type": "reasoning",
                      "id": "rs_2",
                      "status": "completed",
                      "content": [
                        { "type": "reasoning_text", "text": "确认无他人插话，应上报。" }
                      ]
                    },
                    {
                      "type": "message",
                      "role": "assistant",
                      "status": "completed",
                      "content": [
                        { "type": "output_text", "text": "{\"Decision\":\"Escalate\",\"Reason\":\"24小时内自顶6次且无他人互动\"}" }
                      ]
                    }
                  ],
                  "usage": {
                    "input_tokens": 350,
                    "output_tokens": 55,
                    "total_tokens": 405,
                    "input_tokens_details": { "cached_tokens": 220 },
                    "output_tokens_details": { "reasoning_tokens": 25 }
                  }
                }
                """);
        });

        await using var provider = BuildProvider(handler, apiKey: "test-key");
        var runner = provider.GetRequiredService<IAiAgentRunner>();

        var tool = AiToolDefinition.Create(
            "lookup_context",
            "查询帖子上下文",
            AgentTestJsonContext.Default.LookupArgs,
            (args, _) => Task.FromResult($"{{\"query\":\"{args.Query}\",\"limit\":{args.Limit},\"items\":6}}"));

        var result = await runner.RunAsync(
            new AiAgentRequest
            {
                Instructions = "你是论坛风控预审员",
                Input = "检查用户 1001",
                Tools = [tool],
                Effort = AiReasoningEffort.Low,
            },
            AgentTestJsonContext.Default.VerdictOutput);

        Assert.Equal("Escalate", result.Output.Decision);
        Assert.Equal("24小时内自顶6次且无他人互动", result.Output.Reason);
        Assert.Equal(2, result.TurnsUsed);
        Assert.False(result.ForcedFinalTurn);
        Assert.Single(result.Traces);
        Assert.True(result.Traces[0].Succeeded);
        Assert.Equal("lookup_context", result.Traces[0].ToolName);
        Assert.Equal(550, result.TotalUsage.InputTokens);
        Assert.Equal(370, result.TotalUsage.CachedInputTokens);
        Assert.Equal(100, result.TotalUsage.OutputTokens);
        Assert.Equal(45, result.TotalUsage.ReasoningTokens);

        // 校验第 2 轮发送给 DeepSeek 的 input 精确包含 user -> reasoning -> function_call -> function_call_output
        Assert.Equal(2, handler.RecordedBodies.Count);
        using var doc = JsonDocument.Parse(handler.RecordedBodies[1]);
        var root = doc.RootElement;
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.Equal("low", root.GetProperty("reasoning").GetProperty("effort").GetString());
        var input = root.GetProperty("input");
        Assert.Equal(4, input.GetArrayLength());
        Assert.Equal("message", input[0].GetProperty("type").GetString());
        Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
        Assert.Equal("先查帖子上下文确认是否有人插话。", input[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
        Assert.Equal("call_abc", input[2].GetProperty("call_id").GetString());
        Assert.Equal("function_call_output", input[3].GetProperty("type").GetString());
        Assert.Equal("call_abc", input[3].GetProperty("call_id").GetString());
        Assert.Contains("thread-42", input[3].GetProperty("output").GetString());
    }

    [Fact]
    public async Task ToolErrors_UnknownToolInvalidJsonAndException_AreFedBackToModel()
    {
        var turn = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            turn++;
            if (turn == 1)
            {
                return OkJson("""
                    {
                      "id": "resp_err_1",
                      "model": "deepseek-flash",
                      "status": "completed",
                      "output": [
                        { "type": "function_call", "call_id": "c1", "name": "nonexistent_tool", "arguments": "{}" },
                        { "type": "function_call", "call_id": "c2", "name": "boom_tool", "arguments": "not-json" },
                        { "type": "function_call", "call_id": "c3", "name": "boom_tool", "arguments": "{}" }
                      ],
                      "usage": { "input_tokens": 50, "output_tokens": 10, "total_tokens": 60 }
                    }
                    """);
            }

            return OkJson("""
                {
                  "id": "resp_err_2",
                  "model": "deepseek-flash",
                  "status": "completed",
                  "output": [
                    {
                      "type": "message",
                      "role": "assistant",
                      "content": [
                        { "type": "output_text", "text": "{\"Decision\":\"Dismiss\",\"Reason\":\"工具失败后保守放行\"}" }
                      ]
                    }
                  ],
                  "usage": { "input_tokens": 80, "output_tokens": 15, "total_tokens": 95 }
                }
                """);
        });

        await using var provider = BuildProvider(handler, apiKey: "test-key");
        var runner = provider.GetRequiredService<IAiAgentRunner>();

        var boomTool = AiToolDefinition.CreateParameterless(
            "boom_tool",
            "必定抛异常的测试工具",
            _ => throw new InvalidOperationException("模拟故障"));

        var result = await runner.RunAsync(
            new AiAgentRequest
            {
                Instructions = "sys",
                Input = "run",
                Tools = [boomTool],
                Effort = AiReasoningEffort.None,
            },
            AgentTestJsonContext.Default.VerdictOutput);

        Assert.Equal("Dismiss", result.Output.Decision);
        Assert.Equal(3, result.Traces.Count);
        Assert.All(result.Traces, trace => Assert.False(trace.Succeeded));

        using var doc = JsonDocument.Parse(handler.RecordedBodies[1]);
        var input = doc.RootElement.GetProperty("input");
        // user + 3 function_call + 3 function_call_output = 7
        Assert.Equal(7, input.GetArrayLength());
        Assert.Contains("未知工具", input[4].GetProperty("output").GetString());
        Assert.Contains("不是合法 JSON 对象", input[5].GetProperty("output").GetString());
        Assert.Contains("模拟故障", input[6].GetProperty("output").GetString());
    }

    [Fact]
    public async Task MaxTurnsReached_ForcesFinalTurnWithToolChoiceNone_AndKeepsToolsForPrefixCache()
    {
        var turn = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            turn++;
            if (turn <= 2)
            {
                return OkJson($$"""
                    {
                      "id": "resp_{{turn}}",
                      "model": "deepseek-flash",
                      "status": "completed",
                      "output": [
                        { "type": "function_call", "call_id": "call_{{turn}}", "name": "ping", "arguments": "{}" }
                      ],
                      "usage": { "input_tokens": 50, "output_tokens": 10, "total_tokens": 60 }
                    }
                    """);
            }

            return OkJson("""
                {
                  "id": "resp_final",
                  "model": "deepseek-flash",
                  "status": "completed",
                  "output": [
                    {
                      "type": "message",
                      "role": "assistant",
                      "content": [
                        { "type": "output_text", "text": "{\"Decision\":\"Escalate\",\"Reason\":\"强制收口结论\"}" }
                      ]
                    }
                  ],
                  "usage": { "input_tokens": 120, "output_tokens": 20, "total_tokens": 140 }
                }
                """);
        });

        await using var provider = BuildProvider(handler, apiKey: "test-key");
        var runner = provider.GetRequiredService<IAiAgentRunner>();
        var pingTool = AiToolDefinition.CreateParameterless(
            "ping",
            "返回超长输出用于同时校验截断",
            _ => Task.FromResult(new string('A', 300)));

        var result = await runner.RunAsync(
            new AiAgentRequest
            {
                Instructions = "sys",
                Input = "investigate",
                Tools = [pingTool],
                MaxTurns = 2,
                MaxToolOutputChars = 150,
            },
            AgentTestJsonContext.Default.VerdictOutput);

        Assert.True(result.ForcedFinalTurn);
        Assert.Equal(3, result.TurnsUsed);
        Assert.Equal("强制收口结论", result.Output.Reason);
        Assert.All(result.Traces, t => Assert.True(t.OutputLength <= 150));

        // 校验第 3 轮（强制收口轮）的 tool_choice="none" 且 tools 依然存在
        using var doc = JsonDocument.Parse(handler.RecordedBodies[2]);
        Assert.Equal("none", doc.RootElement.GetProperty("tool_choice").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("tools").GetArrayLength());
    }

    [Fact]
    public async Task TotalTimeout_ThrowsAiTransientException()
    {
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return OkJson("{}");
        });

        await using var provider = BuildProvider(handler, apiKey: "test-key");
        var runner = provider.GetRequiredService<IAiAgentRunner>();

        await Assert.ThrowsAsync<AiTransientException>(() =>
            runner.RunAsync(
                new AiAgentRequest
                {
                    Instructions = "sys",
                    Input = "slow",
                    TotalTimeout = TimeSpan.FromMilliseconds(150),
                },
                AgentTestJsonContext.Default.VerdictOutput));
    }

    [Fact]
    public async Task MissingApiKey_ReportsUnavailableAndThrowsAiNotConfiguredException()
    {
        var handler = new StubHttpHandler((_, _) => OkJson("{}"));
        await using var provider = BuildProvider(handler, apiKey: null);
        var runner = provider.GetRequiredService<IAiAgentRunner>();

        Assert.False(runner.IsAvailable);
        await Assert.ThrowsAsync<AiNotConfiguredException>(() =>
            runner.RunAsync(
                new AiAgentRequest { Instructions = "sys", Input = "test" },
                AgentTestJsonContext.Default.VerdictOutput));
    }

    private static ServiceProvider BuildProvider(StubHttpHandler handler, string? apiKey)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger>(_ => new LoggerBuilder()
            .SetLoggerName($"AiTest-{Guid.NewGuid():N}")
            .Build());

        services.AddLunariumAi(options =>
        {
            options.ApiKey = apiKey;
            options.ApiKeyEnvironmentVariable = "LUNARIUM_TEST_UNSET_AI_KEY";
            options.MaxRetries = 0;
            options.RequestTimeout = TimeSpan.FromSeconds(5);
        });

        services.AddHttpClient(ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage OkJson(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<string, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHttpHandler(Func<string, CancellationToken, HttpResponseMessage> responder)
            : this((body, ct) => Task.FromResult(responder(body, ct)))
        {
        }

        public StubHttpHandler(Func<string, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public List<string> RecordedBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            RecordedBodies.Add(body);
            return await _responder(body, cancellationToken);
        }
    }
}
