using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Proto.Health;
using Lunarium.Bot.Ticket.Health;
using Lunarium.Bot.Ticket.Model;
using Lunarium.Logging;

namespace Lunarium.Bot.Ticket.TicketService;

/// <summary>
/// 用 LLM 为待审核工单生成"通过 / 拒绝"建议。
/// <para>
/// 本服务<b>永不抛出业务异常</b>：配置关闭、未配置 Key、超时、限流、返回格式异常都降级为 <see langword="null"/>，
/// 由审核卡片显示"未启用或生成失败"，绝不让 AI 故障阻断建单。
/// </para>
/// </summary>
public sealed class TicketSuggestionService
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<TicketConfig> _configLoader;
    private readonly IAiClient _ai;
    private readonly ITicketHealthReporter _healthReporter;

    public TicketSuggestionService(
        ILogger logger,
        ConfigLoader<TicketConfig> configLoader,
        IAiClient ai)
        : this(logger, configLoader, ai, healthReporter: null)
    {
    }

    internal TicketSuggestionService(
        ILogger logger,
        ConfigLoader<TicketConfig> configLoader,
        IAiClient ai,
        ITicketHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("TicketService.TicketSuggestionService");
        _configLoader = configLoader;
        _ai = ai;
        _healthReporter = healthReporter ?? NullTicketHealthReporter.Instance;
    }

    /// <summary>AI 建议开关已启用且已配置可用 API Key；未启用时调用方应直接跳过。</summary>
    public bool IsAvailable => _configLoader.Value.AiConfig.Enabled && _ai.IsAvailable;

    /// <summary>为一张待审核工单生成建议；失败返回 <see langword="null"/>。</summary>
    public async Task<LLMSuggestion?> SuggestAsync(TicketData ticket, CancellationToken cancellationToken = default)
    {
        var aiConfig = _configLoader.Value.AiConfig;
        if (!aiConfig.Enabled)
        {
            return null;
        }

        if (!_ai.IsAvailable)
        {
            _logger.Warning(
                "LLM 未配置 API Key，跳过建议生成: {Ticket}（ApiKeyFile 不可读、环境变量 {Variable} 不存在且未在运行期设置）",
                ticket, aiConfig.ApiKeyEnvironmentVariable);
            return null;
        }

        var request = new AiCompletionRequest
        {
            // 指令恒定 → 命中 DeepSeek 前缀缓存
            Instructions = LLMSuggestion.FormatStructPrompt,
            Input = BuildInput(ticket),
            Effort = aiConfig.ParseReasoningEffort(),
            Temperature = 0.2,
        };

        var suggestTimeout = TimeSpan.FromSeconds(aiConfig.RequestTimeoutSeconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(suggestTimeout);

        try
        {
            var suggestion = await _ai.CompleteAsAsync(
                request, LLMSuggestionJsonContext.Default.LLMSuggestion, timeoutCts.Token);

            // 模型可能把"通过"写成空字符串而不是省略字段；统一归一化为 null
            if (string.IsNullOrWhiteSpace(suggestion.RejectReason))
            {
                suggestion = suggestion with { RejectReason = null };
            }

            _logger.Info("LLM 建议已生成: {Ticket} 建议={Suggestion} 建议拒绝={HasRejectReason}",
                ticket, suggestion.Suggestion, suggestion.RejectReason is not null);

            _healthReporter.ResolveIncidentIfActive("AI", "ai-auth", "LLM 审核建议鉴权已恢复正常");
            _healthReporter.ResolveIncidentIfActive("AI", "ai-balance", "LLM 审核建议余额已恢复正常");
            _healthReporter.ResolveIncidentIfActive("AI", "ai-transient", "LLM 审核建议调用已恢复正常");

            return suggestion;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Warning("LLM 建议生成超时（{Timeout} 秒）: {Ticket}", suggestTimeout.TotalSeconds, ticket);
            _healthReporter.ReportIncident(
                "AI",
                IncidentSeverity.Warning,
                "LLM 审核建议生成超时",
                $"工单 {ticket}，超时阈值 {suggestTimeout.TotalSeconds:F0}s",
                "ai-transient");
            return null;
        }
        catch (AiAuthenticationException ex)
        {
            _logger.Error(ex, "LLM 建议生成鉴权失败: {Ticket}", ticket);
            _healthReporter.ReportIncident(
                "AI",
                IncidentSeverity.Error,
                "LLM API 密钥鉴权失败",
                $"工单 {ticket}: {ex.Message}",
                "ai-auth");
            return null;
        }
        catch (AiInsufficientBalanceException ex)
        {
            _logger.Error(ex, "LLM 建议生成失败（余额不足）: {Ticket}", ticket);
            _healthReporter.ReportIncident(
                "AI",
                IncidentSeverity.Error,
                "LLM 账户余额不足",
                $"工单 {ticket}: {ex.Message}",
                "ai-balance");
            return null;
        }
        catch (AiNotConfiguredException ex)
        {
            _logger.Warning("LLM 未配置 API Key，跳过建议生成: {Ticket} {Message}", ticket, ex.Message);
            return null;
        }
        catch (AiException ex)
        {
            _logger.Warning("LLM 建议生成失败: {Ticket} {ErrorType}: {Message}", ticket, ex.GetType().Name, ex.Message);
            _healthReporter.ReportIncident(
                "AI",
                IncidentSeverity.Warning,
                "LLM 审核建议生成失败",
                $"工单 {ticket} ({ex.GetType().Name}): {ex.Message}",
                "ai-transient");
            return null;
        }
    }

    /// <summary>把工单信息拼成输入文本；易变内容只放 <c>Input</c>，不要写进 Instructions。</summary>
    private static string BuildInput(TicketData ticket)
    {
        var secondary = string.IsNullOrWhiteSpace(ticket.SecondaryContent)
            ? string.Empty
            : $"""

              --- 附加信息 ---
              {ticket.SecondaryContent}
              """;

        return $"""
            工单编号: {ticket}
            一级分类: {ticket.TicketType.Describe()}
            二级分类: {ticket.TicketCategory.Describe()}
            提交人: {ticket.TicketCreator.DisplayName} ({ticket.TicketCreator.UserName})
            提交时间: {ticket.CreatedAt:yyyy-MM-dd HH:mm:ss zzz}

            Note: this is only the initial submission; the ticket channel has not been created yet.
            Evidence (screenshots, links, user IDs) is normally provided later inside the channel.

            --- 工单正文 ---
            {ticket.Content}{secondary}
            """;
    }
}
