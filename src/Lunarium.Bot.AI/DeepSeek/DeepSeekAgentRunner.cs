using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Lunarium.Logging;

namespace Lunarium.Bot.AI.DeepSeek;

/// <summary>
///     基于 DeepSeek Responses API 的多轮 Tool-Calling Agent 运行器。
///     <para>
///         每轮将 <c>reasoning</c>、<c>function_call</c> 与 <c>function_call_output</c> 按序回传，
///         满足 DeepSeek 思考模式 + 工具调用协议要求，同时保持 <c>instructions</c> 与 <c>tools</c> 前缀恒定以命中 KV 缓存。
///     </para>
/// </summary>
internal sealed class DeepSeekAgentRunner : IAiAgentRunner
{
    private const int ArgumentSummaryMaxLength = 160;
    private const string TruncatedMarker = "\n...[输出过长已截断]";

    private readonly DeepSeekResponsesTransport _transport;
    private readonly ILogger _logger;

    public DeepSeekAgentRunner(DeepSeekResponsesTransport transport, ILogger logger)
    {
        _transport = transport;
        _logger = logger.ForContext("Lunarium.AI.Agent");
    }

    public bool IsAvailable => _transport.IsAvailable;

    public async Task<AiAgentResult<T>> RunAsync<T>(
        AiAgentRequest request,
        JsonTypeInfo<T> outputTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(outputTypeInfo);

        var options = _transport.CurrentOptions;
        Validate(request, options);

        var model = string.IsNullOrWhiteSpace(request.Model) ? options.DefaultModel : request.Model;
        var toolMap = BuildToolMap(request.Tools);
        var wireTools = BuildWireTools(request.Tools);
        var outputFormat = AiOutputFormat.JsonSchema(
            AiSchema.NameFor(outputTypeInfo.Type),
            AiSchema.Export(outputTypeInfo));

        var inputItems = new List<ResponsesInputItem>
        {
            ResponsesInputItem.UserMessage(request.Input),
        };
        var traces = new List<AiAgentToolTrace>();
        var totalInputTokens = 0;
        var totalCachedTokens = 0;
        var totalOutputTokens = 0;
        var totalReasoningTokens = 0;
        var resolvedModel = model;
        var turnsUsed = 0;

        var stopwatch = Stopwatch.StartNew();
        using var totalTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalTimeoutCts.CancelAfter(request.TotalTimeout);
        var runToken = totalTimeoutCts.Token;

        try
        {
            for (var turn = 1; turn <= request.MaxTurns; turn++)
            {
                runToken.ThrowIfCancellationRequested();

                var wireRequest = BuildWireRequest(
                    request,
                    model,
                    inputItems,
                    wireTools,
                    toolChoice: wireTools is null ? null : "auto",
                    outputFormat);

                var response = await _transport.SendAsync(wireRequest, runToken);
                turnsUsed++;
                resolvedModel = response.Model ?? resolvedModel;
                AccumulateUsage(
                    response,
                    ref totalInputTokens,
                    ref totalCachedTokens,
                    ref totalOutputTokens,
                    ref totalReasoningTokens);

                var toolCalls = ExtractFunctionCalls(response);
                if (toolCalls.Count == 0)
                {
                    var result = await FinalizeWithRepairAsync(
                        request,
                        model,
                        inputItems,
                        wireTools,
                        outputFormat,
                        response,
                        outputTypeInfo,
                        resolvedModel,
                        turnsUsed,
                        traces,
                        totalInputTokens,
                        totalCachedTokens,
                        totalOutputTokens,
                        totalReasoningTokens,
                        stopwatch,
                        forcedFinalTurn: false,
                        runToken);

                    LogCompletion(result, request);
                    return result;
                }

                // 回传本轮 reasoning / message / function_call，再执行工具回填 function_call_output。
                AppendAssistantTurnItems(inputItems, response, toolCalls, turn);
                await ExecuteToolCallsAsync(
                    toolCalls,
                    toolMap,
                    inputItems,
                    traces,
                    turn,
                    request.MaxToolOutputChars,
                    runToken);
            }

            // 达到 MaxTurns 仍有工具调用：保留 tools 数组以维持前缀缓存与思考模式兼容，并用 tool_choice = "none" 强制收口。
            runToken.ThrowIfCancellationRequested();

            var finalRequest = BuildWireRequest(
                request,
                model,
                inputItems,
                wireTools,
                toolChoice: wireTools is null ? null : "none",
                outputFormat);

            var finalResponse = await _transport.SendAsync(finalRequest, runToken);
            turnsUsed++;
            resolvedModel = finalResponse.Model ?? resolvedModel;
            AccumulateUsage(
                finalResponse,
                ref totalInputTokens,
                ref totalCachedTokens,
                ref totalOutputTokens,
                ref totalReasoningTokens);

            if (ExtractFunctionCalls(finalResponse).Count > 0)
            {
                throw new AiResponseFormatException(
                    "强制收口轮（tool_choice=none）仍返回了工具调用，无法得到最终结构化输出。");
            }

            var forcedResult = await FinalizeWithRepairAsync(
                request,
                model,
                inputItems,
                wireTools,
                outputFormat,
                finalResponse,
                outputTypeInfo,
                resolvedModel,
                turnsUsed,
                traces,
                totalInputTokens,
                totalCachedTokens,
                totalOutputTokens,
                totalReasoningTokens,
                stopwatch,
                forcedFinalTurn: true,
                runToken);

            LogCompletion(forcedResult, request);
            return forcedResult;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && totalTimeoutCts.IsCancellationRequested)
        {
            throw new AiTransientException(
                $"AI Agent 运行超过总超时上限（{request.TotalTimeout.TotalSeconds:0} 秒，已执行 {turnsUsed} 轮）。");
        }
    }

    private static void Validate(AiAgentRequest request, AiOptions options)
    {
        if (string.IsNullOrWhiteSpace(request.Instructions))
        {
            throw new ArgumentException("Instructions 不能为空。", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Input))
        {
            throw new ArgumentException("Input 不能为空。", nameof(request));
        }

        if (request.Input.Length > options.MaxInputCharacters)
        {
            throw new AiInputTooLargeException(request.Input.Length, options.MaxInputCharacters);
        }

        if (request.MaxTurns < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxTurns 必须至少为 1。");
        }

        if (request.TotalTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "TotalTimeout 必须大于 0。");
        }

        if (request.MaxToolOutputChars < 128)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxToolOutputChars 必须至少为 128。");
        }

        if (request.MaxOutputTokens is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxOutputTokens 必须大于 0。");
        }

        if (request.MaxFormatRepairAttempts is < 0 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxFormatRepairAttempts 必须在 0 到 3 之间。");
        }

        if (request.Temperature is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Temperature 必须在 0 到 2 之间。");
        }
    }

    private static Dictionary<string, AiToolDefinition> BuildToolMap(IReadOnlyList<AiToolDefinition> tools)
    {
        var map = new Dictionary<string, AiToolDefinition>(tools.Count, StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            AiToolDefinition.ValidateName(tool.Name);

            if (!map.TryAdd(tool.Name, tool))
            {
                throw new ArgumentException($"工具名称重复: '{tool.Name}'。", nameof(tools));
            }
        }

        return map;
    }

    private static List<ResponsesFunctionTool>? BuildWireTools(IReadOnlyList<AiToolDefinition> tools)
    {
        if (tools.Count == 0)
        {
            return null;
        }

        var list = new List<ResponsesFunctionTool>(tools.Count);
        foreach (var tool in tools)
        {
            list.Add(new ResponsesFunctionTool
            {
                Name = tool.Name,
                Description = tool.Description,
                Parameters = tool.ParametersSchema,
            });
        }

        return list;
    }

    private static ResponsesRequest BuildWireRequest(
        AiAgentRequest request,
        string model,
        List<ResponsesInputItem> inputItems,
        List<ResponsesFunctionTool>? wireTools,
        string? toolChoice,
        AiOutputFormat outputFormat) => new()
    {
        Model = model,
        Instructions = request.Instructions,
        Input = inputItems,
        Tools = wireTools,
        ToolChoice = toolChoice,
        Reasoning = new ReasoningOptions { Effort = DeepSeekResponsesTransport.ToWire(request.Effort) },
        Text = new TextOptions { Format = DeepSeekResponsesTransport.ToWire(outputFormat) },
        MaxOutputTokens = request.MaxOutputTokens,
        Temperature = request.Temperature,
    };

    private static List<NormalizedToolCall> ExtractFunctionCalls(ResponsesResponse response)
    {
        var calls = new List<NormalizedToolCall>();
        if (response.Output is not { Count: > 0 } output)
        {
            return calls;
        }

        for (var i = 0; i < output.Count; i++)
        {
            var item = output[i];
            if (!string.Equals(item.Type, "function_call", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            calls.Add(new NormalizedToolCall(
                Index: i,
                CallId: item.CallId,
                Name: item.Name ?? string.Empty,
                Arguments: string.IsNullOrWhiteSpace(item.Arguments) ? "{}" : item.Arguments));
        }

        return calls;
    }

    private static void AppendAssistantTurnItems(
        List<ResponsesInputItem> inputItems,
        ResponsesResponse response,
        List<NormalizedToolCall> toolCalls,
        int turn)
    {
        if (response.Output is null)
        {
            return;
        }

        var callIndexMap = new Dictionary<int, string>(toolCalls.Count);
        for (var idx = 0; idx < toolCalls.Count; idx++)
        {
            var call = toolCalls[idx];
            var resolvedCallId = string.IsNullOrWhiteSpace(call.CallId)
                ? $"call_t{turn}_{idx}"
                : call.CallId;
            toolCalls[idx] = call with { CallId = resolvedCallId };
            callIndexMap[call.Index] = resolvedCallId;
        }

        for (var i = 0; i < response.Output.Count; i++)
        {
            var item = response.Output[i];
            if (string.Equals(item.Type, "reasoning", StringComparison.OrdinalIgnoreCase))
            {
                var parts = new List<InputContent>();
                if (item.Content is not null)
                {
                    foreach (var part in item.Content)
                    {
                        if (string.Equals(part.Type, "reasoning_text", StringComparison.Ordinal)
                            && part.Text is not null)
                        {
                            parts.Add(new InputContent { Type = "reasoning_text", Text = part.Text });
                        }
                    }
                }

                if (parts.Count > 0)
                {
                    inputItems.Add(ResponsesInputItem.Reasoning(parts));
                }

                continue;
            }

            if (string.Equals(item.Type, "message", StringComparison.OrdinalIgnoreCase)
                && item.Content is not null)
            {
                var textBuilder = new StringBuilder();
                foreach (var part in item.Content)
                {
                    if (string.Equals(part.Type, "output_text", StringComparison.Ordinal)
                        && !string.IsNullOrEmpty(part.Text))
                    {
                        textBuilder.Append(part.Text);
                    }
                }

                if (textBuilder.Length > 0)
                {
                    inputItems.Add(ResponsesInputItem.AssistantMessage(textBuilder.ToString()));
                }

                continue;
            }

            if (string.Equals(item.Type, "function_call", StringComparison.OrdinalIgnoreCase)
                && callIndexMap.TryGetValue(i, out var callId))
            {
                var arguments = string.IsNullOrWhiteSpace(item.Arguments) ? "{}" : item.Arguments;
                inputItems.Add(ResponsesInputItem.FunctionCall(callId, item.Name ?? string.Empty, arguments));
            }
        }
    }

    private async Task ExecuteToolCallsAsync(
        List<NormalizedToolCall> toolCalls,
        Dictionary<string, AiToolDefinition> toolMap,
        List<ResponsesInputItem> inputItems,
        List<AiAgentToolTrace> traces,
        int turn,
        int maxToolOutputChars,
        CancellationToken cancellationToken)
    {
        foreach (var call in toolCalls)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var callId = call.CallId!;
            var toolWatch = Stopwatch.StartNew();
            var succeeded = false;
            string outputText;

            if (!toolMap.TryGetValue(call.Name, out var tool))
            {
                outputText = SerializeToolError($"未知工具 '{call.Name}'，请仅调用已声明的工具。");
            }
            else if (!TryParseArguments(call.Arguments, out var argsElement, out var parseError))
            {
                outputText = SerializeToolError($"工具参数不是合法 JSON 对象: {parseError}");
            }
            else
            {
                try
                {
                    var rawOutput = await tool.ExecuteAsync(argsElement, cancellationToken);
                    outputText = TruncateToolOutput(rawOutput ?? string.Empty, maxToolOutputChars);
                    succeeded = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Agent 工具执行失败: Tool={ToolName}, Turn={Turn}, CallId={CallId}",
                        call.Name, turn, callId);
                    outputText = SerializeToolError($"工具执行失败: {ex.Message}");
                }
            }

            toolWatch.Stop();
            inputItems.Add(ResponsesInputItem.FunctionCallOutput(callId, outputText));
            traces.Add(new AiAgentToolTrace(
                Turn: turn,
                ToolName: call.Name,
                CallId: callId,
                ArgumentsSummary: SummarizeArguments(call.Arguments),
                Succeeded: succeeded,
                OutputLength: outputText.Length,
                Duration: toolWatch.Elapsed));
        }
    }

    private static bool TryParseArguments(string rawArguments, out JsonElement element, out string error)
    {
        try
        {
            using var document = JsonDocument.Parse(rawArguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                element = default;
                error = $"期望 JSON 对象，实际为 {document.RootElement.ValueKind}";
                return false;
            }

            element = document.RootElement.Clone();
            error = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            element = default;
            error = ex.Message;
            return false;
        }
    }

    private static string SerializeToolError(string message) =>
        JsonSerializer.Serialize(new ToolErrorPayload { Error = message }, AiJsonContext.Relaxed.ToolErrorPayload);

    private static string TruncateToolOutput(string output, int maxChars)
    {
        if (output.Length <= maxChars)
        {
            return output;
        }

        var keep = Math.Max(0, maxChars - TruncatedMarker.Length);
        return string.Concat(output.AsSpan(0, keep), TruncatedMarker);
    }

    private static string SummarizeArguments(string arguments)
    {
        var singleLine = arguments.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= ArgumentSummaryMaxLength
            ? singleLine
            : string.Concat(singleLine.AsSpan(0, ArgumentSummaryMaxLength), "…");
    }

    private static void AccumulateUsage(
        ResponsesResponse response,
        ref int totalInput,
        ref int totalCached,
        ref int totalOutput,
        ref int totalReasoning)
    {
        var usage = DeepSeekResponsesTransport.ExtractUsage(response);
        totalInput += usage.InputTokens;
        totalCached += usage.CachedInputTokens;
        totalOutput += usage.OutputTokens;
        totalReasoning += usage.ReasoningTokens;
    }

    private async Task<AiAgentResult<T>> FinalizeWithRepairAsync<T>(
        AiAgentRequest request,
        string model,
        List<ResponsesInputItem> inputItems,
        List<ResponsesFunctionTool>? wireTools,
        AiOutputFormat outputFormat,
        ResponsesResponse initialResponse,
        JsonTypeInfo<T> outputTypeInfo,
        string resolvedModel,
        int turnsUsed,
        List<AiAgentToolTrace> traces,
        int totalInput,
        int totalCached,
        int totalOutput,
        int totalReasoning,
        Stopwatch stopwatch,
        bool forcedFinalTurn,
        CancellationToken runToken)
    {
        var currentResponse = initialResponse;
        var formatRepairTurnsUsed = 0;

        while (true)
        {
            try
            {
                return FinalizeOutput(
                    currentResponse,
                    outputTypeInfo,
                    resolvedModel,
                    turnsUsed,
                    traces,
                    totalInput,
                    totalCached,
                    totalOutput,
                    totalReasoning,
                    stopwatch.Elapsed,
                    forcedFinalTurn,
                    formatRepairTurnsUsed);
            }
            catch (AiResponseFormatException ex)
            {
                var finishReason = DeepSeekResponsesTransport.ResolveFinishReason(currentResponse);
                if (finishReason != AiFinishReason.Completed
                    || formatRepairTurnsUsed >= request.MaxFormatRepairAttempts)
                {
                    if (formatRepairTurnsUsed > 0)
                    {
                        _logger.Warning(
                            "AI Agent 格式修复失败，停止重试: turns={Turns} repairs={Repairs} finishReason={FinishReason} in={InputTokens} cached={CachedTokens} out={OutputTokens} reasoning={ReasoningTokens}",
                            turnsUsed,
                            formatRepairTurnsUsed,
                            finishReason,
                            totalInput,
                            totalCached,
                            totalOutput,
                            totalReasoning);
                    }

                    throw;
                }

                _logger.Warning(
                    "AI Agent 结构化输出解析失败，准备发起格式修复轮（{Attempt}/{MaxAttempts}）: turns={Turns} error={Error} responseLength={ResponseLength} responseHash={ResponseHash} in={InputTokens} cached={CachedTokens} out={OutputTokens} reasoning={ReasoningTokens}",
                    formatRepairTurnsUsed + 1,
                    request.MaxFormatRepairAttempts,
                    turnsUsed,
                    ex.Message,
                    ex.ResponseBody?.Length ?? 0,
                    ShortHash(ex.ResponseBody),
                    totalInput,
                    totalCached,
                    totalOutput,
                    totalReasoning);

                // 保留本轮失败输出的 reasoning / message 上下文以维持前缀缓存，并要求模型仅按 Schema 重新输出纯 JSON。
                AppendAssistantTurnItems(inputItems, currentResponse, [], turnsUsed);
                inputItems.Add(ResponsesInputItem.UserMessage(
                    $"你的上一条回复无法按目标 JSON Schema 解析（{ex.Message}）。" +
                    "请仅重新输出一个严格符合目标 JSON Schema 的纯 JSON 对象，不要包含任何解释性文字、前后缀或 Markdown 代码块。"));

                runToken.ThrowIfCancellationRequested();

                var repairRequest = BuildWireRequest(
                    request,
                    model,
                    inputItems,
                    wireTools,
                    toolChoice: wireTools is null ? null : "none",
                    outputFormat);

                var repairResponse = await _transport.SendAsync(repairRequest, runToken);
                turnsUsed++;
                formatRepairTurnsUsed++;
                resolvedModel = repairResponse.Model ?? resolvedModel;
                AccumulateUsage(
                    repairResponse,
                    ref totalInput,
                    ref totalCached,
                    ref totalOutput,
                    ref totalReasoning);

                if (ExtractFunctionCalls(repairResponse).Count > 0)
                {
                    _logger.Warning(
                        "AI Agent 格式修复轮仍返回工具调用: turns={Turns} repairs={Repairs} in={InputTokens} cached={CachedTokens} out={OutputTokens} reasoning={ReasoningTokens}",
                        turnsUsed,
                        formatRepairTurnsUsed,
                        totalInput,
                        totalCached,
                        totalOutput,
                        totalReasoning);
                    throw new AiResponseFormatException(
                        "格式修复轮（tool_choice=none）仍返回了工具调用，无法得到最终结构化输出。",
                        AiErrorMapper.Snippet(DeepSeekResponsesTransport.ExtractText(repairResponse)));
                }

                currentResponse = repairResponse;
            }
        }
    }

    private static AiAgentResult<T> FinalizeOutput<T>(
        ResponsesResponse response,
        JsonTypeInfo<T> outputTypeInfo,
        string resolvedModel,
        int turnsUsed,
        List<AiAgentToolTrace> traces,
        int totalInput,
        int totalCached,
        int totalOutput,
        int totalReasoning,
        TimeSpan elapsed,
        bool forcedFinalTurn,
        int formatRepairTurnsUsed)
    {
        var text = DeepSeekResponsesTransport.ExtractText(response);
        var finishReason = DeepSeekResponsesTransport.ResolveFinishReason(response);
        var structured = DeepSeekResponsesTransport.ParseStructured(text, finishReason);

        T? output;
        try
        {
            output = JsonSerializer.Deserialize(structured, outputTypeInfo);
        }
        catch (JsonException ex)
        {
            throw new AiResponseFormatException(
                $"结构化输出无法反序列化为 {outputTypeInfo.Type.Name}: {ex.Message}", AiErrorMapper.Snippet(text));
        }

        if (output is null)
        {
            throw new AiResponseFormatException(
                $"结构化输出反序列化为 {outputTypeInfo.Type.Name} 的结果为 null。", AiErrorMapper.Snippet(text));
        }

        return new AiAgentResult<T>
        {
            Output = output,
            RawText = text,
            TotalUsage = new AiUsage
            {
                InputTokens = totalInput,
                CachedInputTokens = totalCached,
                OutputTokens = totalOutput,
                ReasoningTokens = totalReasoning,
            },
            TurnsUsed = turnsUsed,
            Traces = traces,
            Model = resolvedModel,
            Duration = elapsed,
            ForcedFinalTurn = forcedFinalTurn,
            FormatRepairTurnsUsed = formatRepairTurnsUsed,
        };
    }

    private static string ShortHash(string? value) =>
        string.IsNullOrEmpty(value)
            ? "none"
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8];

    private void LogCompletion<T>(AiAgentResult<T> result, AiAgentRequest request)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Input)))[..8];

        _logger.Info(
            "AI Agent 完成: model={Model} effort={Effort} turns={Turns} tools={ToolCount} forcedFinal={ForcedFinal} repairs={Repairs} in={InputTokens} cached={CachedTokens} out={OutputTokens} reasoning={ReasoningTokens} hash={Hash} took={Took}s",
            result.Model,
            request.Effort,
            result.TurnsUsed,
            result.Traces.Count,
            result.ForcedFinalTurn,
            result.FormatRepairTurnsUsed,
            result.TotalUsage.InputTokens,
            result.TotalUsage.CachedInputTokens,
            result.TotalUsage.OutputTokens,
            result.TotalUsage.ReasoningTokens,
            hash,
            result.Duration.TotalSeconds.ToString("0.00"));
    }

    private readonly record struct NormalizedToolCall(int Index, string? CallId, string Name, string Arguments);
}
