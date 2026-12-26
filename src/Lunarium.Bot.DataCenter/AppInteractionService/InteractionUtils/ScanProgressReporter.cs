using System.Text;
using Discord;
using Discord.Interactions;
using Discord.Rest;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Logging;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.AppInteractionService;

public class ScanProgressReporter
{
    private const int MaxBodyLength = 3700;
    private const int MaxTitleLength = 160;
    private const string TruncationPrefix = "...\n";

    private readonly SocketInteractionContext _context;
    private readonly ILogger _logger;
    private readonly StringBuilder _description;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private RestUserMessage? _message;
    private string _title = "任务进度";
    private Color _color = Color.Blue;
    private bool _isInitialized;

    public ScanProgressReporter(
        SocketInteractionContext context,
        ILogger logger,
        RateLimitedExecutor rateLimitedExecutor,
        AsyncRetryPolicy httpRetryPolicy)
    {
        _context = context;
        _logger = logger.ForContext("ScanProgressReporter");
        _description = new StringBuilder();
        _rateLimitedExecutor = rateLimitedExecutor;
        _httpRetryPolicy = httpRetryPolicy;
    }

    public async Task ReportStartAsync(string title, Color color)
    {
        try
        {
            _title = string.IsNullOrWhiteSpace(title) ? "任务进度" : title.Slice(MaxTitleLength, "...");
            _color = color;
            var components = BuildComponent(_title, _color, _description.ToString());

            // 限速在重试内部：每次重试尝试都会重新排队取令牌
            _message = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync(
                    async _ => await _context.Channel.SendMessageAsync(
                        components: components,
                        allowedMentions: AllowedMentions.None),
                    token),
                CancellationToken.None);
            _isInitialized = true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "ReportStartAsync 失败");
        }
    }

    public void AppendLine(string description)
    {
        _description.AppendLine(description);
    }

    public async Task ReportProgressAsync(string? description = null, Color? color = null)
    {
        if (_message is not null && _isInitialized)
        {
            try
            {
                if (description is not null) _description.AppendLine(description);
                if (color is not null) _color = color.Value;

                var components = BuildComponent(_title, _color, _description.ToString());
                var message = _message;
                await _httpRetryPolicy.ExecuteAsync(
                    token => _rateLimitedExecutor.WriteAndWaitAsync(
                        async _ => await message.ModifyAsync(property =>
                        {
                            property.Components = components;
                            property.AllowedMentions = AllowedMentions.None;
                        }),
                        token),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "ReportProgressAsync 失败");
            }
        }
        else
        {
            _logger.Warning("ScanProgressReporter 尚未通过 ReportStartAsync 完成初始化");
        }
    }

    public async Task ReportCompleteAsync(string? description = null, string? title = null, Color? color = null)
    {
        if (_message is not null && _isInitialized)
        {
            try
            {
                if (description is not null) _description.AppendLine(description);
                if (!string.IsNullOrWhiteSpace(title)) _title = title.Slice(MaxTitleLength, "...");
                if (color is not null) _color = color.Value;

                var components = BuildComponent(_title, _color, _description.ToString());
                var message = _message;
                await _httpRetryPolicy.ExecuteAsync(
                    token => _rateLimitedExecutor.WriteAndWaitAsync(
                        async _ => await message.ModifyAsync(property =>
                        {
                            property.Components = components;
                            property.AllowedMentions = AllowedMentions.None;
                        }),
                        token),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "ReportCompleteAsync 失败");
            }
        }
        else
        {
            _logger.Warning("ScanProgressReporter 尚未通过 ReportStartAsync 完成初始化");
        }
    }

    internal static MessageComponent BuildComponent(string title, Color color, string body)
    {
        var safeTitle = string.IsNullOrWhiteSpace(title) ? "任务进度" : title.Slice(MaxTitleLength, "...");
        var safeBody = ClampTail(body, MaxBodyLength);

        return new ComponentBuilderV2()
            .WithContainer(container =>
            {
                container.WithAccentColor(color);
                container.WithTextDisplay($"### {safeTitle}");
                container.WithSeparator();
                container.WithTextDisplay(safeBody);
            })
            .Build();
    }

    private static string ClampTail(string body, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "-# 正在执行...";
        }

        if (body.Length <= maxLength)
        {
            return body;
        }

        int keepLength = Math.Max(0, maxLength - TruncationPrefix.Length);
        return TruncationPrefix + body[^keepLength..];
    }
}
