using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lunarium.Logging;

namespace Lunarium.Bot.AI.DeepSeek;

/// <summary>
///     DeepSeek Responses API 的单次推理实现。
/// </summary>
internal sealed class DeepSeekResponsesClient : IAiClient
{
    private readonly DeepSeekResponsesTransport _transport;
    private readonly ILogger _logger;

    public DeepSeekResponsesClient(DeepSeekResponsesTransport transport, ILogger logger)
    {
        _transport = transport;
        _logger = logger.ForContext("Lunarium.AI");
    }

    public bool IsAvailable => _transport.IsAvailable;

    public async Task<AiCompletion> CompleteAsync(
        AiCompletionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var options = _transport.CurrentOptions;
        Validate(request, options);

        var model = string.IsNullOrWhiteSpace(request.Model) ? options.DefaultModel : request.Model;
        var wireRequest = BuildRequest(request, model);
        var stopwatch = Stopwatch.StartNew();

        var parsed = await _transport.SendAsync(wireRequest, cancellationToken);
        var completion = BuildCompletion(parsed, request, model, stopwatch.Elapsed);
        LogSuccess(completion, request, request.Input);
        return completion;
    }

    private static void Validate(AiCompletionRequest request, AiOptions options)
    {
        if (string.IsNullOrWhiteSpace(request.Input))
        {
            throw new ArgumentException("Input 不能为空。", nameof(request));
        }

        if (request.Input.Length > options.MaxInputCharacters)
        {
            throw new AiInputTooLargeException(request.Input.Length, options.MaxInputCharacters);
        }

        if (request.MaxOutputTokens is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxOutputTokens 必须大于 0。");
        }

        if (request.Temperature is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Temperature 必须在 0 到 2 之间。");
        }
    }

    private static ResponsesRequest BuildRequest(AiCompletionRequest request, string model) => new()
    {
        Model = model,
        Instructions = string.IsNullOrWhiteSpace(request.Instructions) ? null : request.Instructions,
        Input = [ResponsesInputItem.UserMessage(request.Input)],
        Reasoning = new ReasoningOptions { Effort = DeepSeekResponsesTransport.ToWire(request.Effort) },
        Text = new TextOptions { Format = DeepSeekResponsesTransport.ToWire(request.Output) },
        MaxOutputTokens = request.MaxOutputTokens,
        Temperature = request.Temperature,
    };

    private static AiCompletion BuildCompletion(
        ResponsesResponse parsed,
        AiCompletionRequest request,
        string requestedModel,
        TimeSpan elapsed)
    {
        var text = DeepSeekResponsesTransport.ExtractText(parsed);
        var finishReason = DeepSeekResponsesTransport.ResolveFinishReason(parsed);

        JsonElement? structured = null;
        if (request.Output.Kind is AiOutputFormatKind.JsonSchema or AiOutputFormatKind.JsonObject)
        {
            structured = DeepSeekResponsesTransport.ParseStructured(text, finishReason);
        }

        return new AiCompletion
        {
            Text = text,
            Structured = structured,
            Usage = DeepSeekResponsesTransport.ExtractUsage(parsed),
            Model = parsed.Model ?? requestedModel,
            ResponseId = parsed.Id,
            FinishReason = finishReason,
            Duration = elapsed,
        };
    }

    private void LogSuccess(AiCompletion completion, AiCompletionRequest request, string input)
    {
        // 工单与消息内容涉及用户隐私：只记录长度与哈希，不记录原文。
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..8];

        _logger.Info(
            "AI 调用完成: model={Model} effort={Effort} finish={Finish} in={InputTokens} cached={CachedTokens} out={OutputTokens} reasoning={ReasoningTokens} len={Length} hash={Hash} took={Took}s",
            completion.Model,
            request.Effort,
            completion.FinishReason,
            completion.Usage.InputTokens,
            completion.Usage.CachedInputTokens,
            completion.Usage.OutputTokens,
            completion.Usage.ReasoningTokens,
            input.Length,
            hash,
            completion.Duration.TotalSeconds.ToString("0.00"));
    }
}
