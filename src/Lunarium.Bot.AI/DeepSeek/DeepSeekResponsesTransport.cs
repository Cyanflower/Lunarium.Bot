using System.Buffers;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Lunarium.Bot.AI.DependencyInjection;
using Lunarium.Logging;

namespace Lunarium.Bot.AI.DeepSeek;

/// <summary>
///     DeepSeek Responses API 的公共 HTTP 传输与响应解析层，供单次客户端与多轮 Agent 运行器共用。
/// </summary>
internal sealed class DeepSeekResponsesTransport
{
    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        AllowTrailingCommas = true,
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAiOptionsAccessor _options;
    private readonly IAiKeyProvider _keyProvider;
    private readonly ILogger _logger;

    public DeepSeekResponsesTransport(
        IHttpClientFactory httpClientFactory,
        IAiOptionsAccessor options,
        IAiKeyProvider keyProvider,
        ILogger logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _keyProvider = keyProvider;
        _logger = logger.ForContext("Lunarium.AI");
    }

    public bool IsAvailable => _keyProvider.GetApiKey() is not null;

    public AiOptions CurrentOptions => _options.CurrentValue;

    /// <summary>发送一次 Responses API 请求并完成重试、错误映射与基础反序列化。</summary>
    public async Task<ResponsesResponse> SendAsync(
        ResponsesRequest wireRequest,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var apiKey = _keyProvider.GetApiKey()
                     ?? throw new AiNotConfiguredException(
                         $"未配置 AI API Key。请配置密钥文件、设置环境变量 {options.ApiKeyEnvironmentVariable}，或在运行期设置中指定。");

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            wireRequest, AiJsonContext.Relaxed.ResponsesRequest);
        var endpoint = BuildEndpoint(options.BaseUrl);
        using var httpClient = _httpClientFactory.CreateClient(ServiceCollectionExtensions.HttpClientName);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(options.RequestTimeout);

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new ByteArrayContent(payload),
                };
                httpRequest.Content.Headers.ContentType =
                    new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                using var httpResponse = await httpClient
                    .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

                var body = await httpResponse.Content
                    .ReadAsStringAsync(timeoutCts.Token);

                if (!httpResponse.IsSuccessStatusCode)
                {
                    var error = AiErrorMapper.Map((int)httpResponse.StatusCode, body);
                    if (!error.IsRetryable || attempt >= options.MaxRetries)
                    {
                        throw error;
                    }

                    var delay = DelayFor(options, attempt);
                    _logger.Warning(
                        "AI 请求失败（HTTP {Status}），{DelayMs}ms 后重试（{Attempt}/{MaxRetries}）。",
                        error.StatusCode, (int)delay.TotalMilliseconds, attempt + 1, options.MaxRetries);

                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                return DeserializeResponse(body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt >= options.MaxRetries)
                {
                    throw new AiTransientException($"AI 请求超时（{options.RequestTimeout.TotalSeconds:0} 秒）。");
                }

                _logger.Warning(
                    "AI 请求超时，重试（{Attempt}/{MaxRetries}）。", attempt + 1, options.MaxRetries);

                await Task.Delay(DelayFor(options, attempt), cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                if (attempt >= options.MaxRetries)
                {
                    throw new AiTransientException("AI 请求网络异常。", ex);
                }

                _logger.Warning(
                    ex, "AI 请求网络异常，重试（{Attempt}/{MaxRetries}）。", attempt + 1, options.MaxRetries);

                await Task.Delay(DelayFor(options, attempt), cancellationToken);
            }
        }
    }

    public static string ToWire(AiReasoningEffort effort) => effort switch
    {
        AiReasoningEffort.Low => "low",
        AiReasoningEffort.High => "high",
        AiReasoningEffort.Max => "max",
        _ => "none",
    };

    public static TextFormat ToWire(AiOutputFormat format) => format.Kind switch
    {
        AiOutputFormatKind.JsonSchema => new TextFormat
        {
            Type = "json_schema",
            Name = format.SchemaName,
            Schema = format.Schema,
        },
        AiOutputFormatKind.JsonObject => new TextFormat { Type = "json_object" },
        _ => new TextFormat { Type = "text" },
    };

    public static string ExtractText(ResponsesResponse response)
    {
        if (response.Output is not { Count: > 0 } output)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var item in output)
        {
            if (!string.Equals(item.Type, "message", StringComparison.OrdinalIgnoreCase)
                || item.Content is null)
            {
                continue;
            }

            foreach (var part in item.Content)
            {
                if (string.Equals(part.Type, "output_text", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(part.Text))
                {
                    builder.Append(part.Text);
                }
            }
        }

        return builder.ToString();
    }

    public static AiFinishReason ResolveFinishReason(ResponsesResponse response)
    {
        if (string.Equals(response.Status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return AiFinishReason.Completed;
        }

        if (!string.Equals(response.Status, "incomplete", StringComparison.OrdinalIgnoreCase))
        {
            return AiFinishReason.Other;
        }

        return response.IncompleteDetails?.Reason?.ToLowerInvariant() switch
        {
            "max_output_tokens" => AiFinishReason.MaxOutputTokens,
            "content_filter" => AiFinishReason.ContentFilter,
            _ => AiFinishReason.Other,
        };
    }

    public static AiUsage ExtractUsage(ResponsesResponse response)
    {
        var usage = response.Usage;
        return new AiUsage
        {
            InputTokens = usage?.InputTokens ?? 0,
            CachedInputTokens = usage?.InputTokensDetails?.CachedTokens ?? 0,
            OutputTokens = usage?.OutputTokens ?? 0,
            ReasoningTokens = usage?.OutputTokensDetails?.ReasoningTokens ?? 0,
        };
    }

    public static JsonElement ParseStructured(string text, AiFinishReason finishReason)
    {
        if (finishReason == AiFinishReason.MaxOutputTokens)
        {
            throw new AiResponseFormatException(
                "模型输出被 max_output_tokens 截断，结构化结果不完整。", AiErrorMapper.Snippet(text));
        }

        if (finishReason == AiFinishReason.ContentFilter)
        {
            throw new AiResponseFormatException(
                "模型输出被内容过滤拦截。", AiErrorMapper.Snippet(text));
        }

        if (finishReason != AiFinishReason.Completed)
        {
            throw new AiResponseFormatException(
                $"模型输出不完整（{finishReason}），无法解析结构化结果。", AiErrorMapper.Snippet(text));
        }

        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            throw new AiResponseFormatException("模型返回了空的 JSON 输出。");
        }

        // 1. 直接解析完整输出（允许模型偶发的尾逗号）
        if (TryParseJson(trimmed, out var direct))
        {
            return direct;
        }

        // 2. 倒序尝试提取文本中内嵌的 Markdown 代码块（容忍前后夹带解释文字）
        var fenceBlocks = ExtractCodeFenceBlocks(trimmed);
        for (var i = fenceBlocks.Count - 1; i >= 0; i--)
        {
            if (TryParseJson(fenceBlocks[i], out var fromFence))
            {
                return fromFence;
            }
        }

        // 3. 词法级平衡大括号提取最后一个合法顶层 JSON 对象（正确跳过字符串字面量与转义）
        if (TryExtractLastBalancedJsonObject(trimmed, out var fromBalanced))
        {
            return fromBalanced;
        }

        throw new AiResponseFormatException("模型返回的内容不是合法 JSON。", AiErrorMapper.Snippet(trimmed));
    }

    private static ResponsesResponse DeserializeResponse(string body)
    {
        ResponsesResponse? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(body, AiJsonContext.Relaxed.ResponsesResponse);
        }
        catch (JsonException ex)
        {
            throw new AiResponseFormatException("无法解析 AI 响应。", ex.Message);
        }

        if (parsed is null)
        {
            throw new AiResponseFormatException("AI 响应为空。");
        }

        if (string.Equals(parsed.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            throw new AiRequestFailedException(
                parsed.Error?.Message ?? "模型调用失败。", parsed.Error?.Code, AiErrorMapper.Snippet(body));
        }

        return parsed;
    }

    private static Uri BuildEndpoint(Uri baseUrl)
    {
        // 保证 BaseUrl 以 '/' 结尾，否则相对路径会吃掉最后一段（例如 /v1）。
        var text = baseUrl.OriginalString;
        if (!text.EndsWith('/'))
        {
            text += "/";
        }

        return new Uri(new Uri(text), "responses");
    }

    private static bool TryParseJson(string candidate, out JsonElement element)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            element = default;
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(candidate);
            element = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            // 严格解析失败时回落到允许尾逗号解析，并重序列化为标准 JSON 字节，
            // 防止未启用 AllowTrailingCommas 的下游 JsonTypeInfo 反序列化 JsonElement 时失败。
        }

        try
        {
            using var lenient = JsonDocument.Parse(candidate, LenientJsonOptions);
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                lenient.RootElement.WriteTo(writer);
            }

            using var normalized = JsonDocument.Parse(buffer.WrittenMemory);
            element = normalized.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }

    /// <summary>提取文本中全部成对的 Markdown 围栏代码块内容（忽略首行语言标识）。</summary>
    private static List<string> ExtractCodeFenceBlocks(string text)
    {
        var blocks = new List<string>();
        var pos = 0;

        while (pos < text.Length)
        {
            var open = text.IndexOf("```", pos, StringComparison.Ordinal);
            if (open < 0)
            {
                break;
            }

            var lineEnd = text.IndexOf('\n', open + 3);
            if (lineEnd < 0)
            {
                break;
            }

            var close = text.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
            if (close < 0)
            {
                break;
            }

            var content = text[(lineEnd + 1)..close].Trim();
            if (content.Length > 0)
            {
                blocks.Add(content);
            }

            pos = close + 3;
        }

        return blocks;
    }

    /// <summary>
    ///     按词法规则扫描文本中的平衡 <c>{ ... }</c> 区间（忽略字符串字面量内部的括号与转义引号），
    ///     返回最后一个可成功解析为 JSON 对象的元素。
    ///     若前置文本意外包含未闭合的孤立 <c>{</c>，会向后滑移起点以继续捞取末尾合法对象。
    /// </summary>
    private static bool TryExtractLastBalancedJsonObject(string text, out JsonElement element)
    {
        JsonElement? lastValid = null;
        var scanFrom = 0;

        while (scanFrom < text.Length)
        {
            var open = text.IndexOf('{', scanFrom);
            if (open < 0)
            {
                break;
            }

            var matchedEnd = FindBalancedObjectEnd(text, open);
            if (matchedEnd < 0)
            {
                // 当前 '{' 未闭合，越过它继续尝试后面的 '{'
                scanFrom = open + 1;
                continue;
            }

            var slice = text[open..(matchedEnd + 1)];
            if (TryParseJson(slice, out var parsed))
            {
                lastValid = parsed;
                scanFrom = matchedEnd + 1;
            }
            else
            {
                // 形如 "{前言 ... {\"k\":1}}" 的非合法外层括号：推进 1 格让内层合法对象仍有机会被提取
                scanFrom = open + 1;
            }
        }

        if (lastValid is { } found)
        {
            element = found;
            return true;
        }

        element = default;
        return false;
    }

    private static int FindBalancedObjectEnd(string text, int startIndex)
    {
        var depth = 0;
        var inString = false;
        var escape = false;

        for (var i = startIndex; i < text.Length; i++)
        {
            var ch = text[i];

            if (inString)
            {
                if (escape)
                {
                    escape = false;
                }
                else if (ch == '\\')
                {
                    escape = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static TimeSpan DelayFor(AiOptions options, int attempt)
    {
        var backoff = options.RetryBaseDelay * Math.Pow(2, attempt);
        return backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 250));
    }
}
