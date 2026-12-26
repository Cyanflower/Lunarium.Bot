using Discord;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.DataFetcher;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.Scheduler;

public class FullSyncAsyncJob : IAsyncJob
{
    internal const string JobName = "同步扫描(增量)";

    private readonly ILogger _logger;
    private readonly ThreadScanner _scanner;
    private readonly DiscordSocketClient _client;
    private readonly DataCenterConfigLoader _configLoader;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly LunariumScheduler? _scheduler;
    private readonly IDataCenterHealthReporter _healthReporter;
    private IChannel? _cacheLogChannel;

    public FullSyncAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoder,
        ThreadScanner scanner,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        [FromKeyedServices("HttpPolicy")] AsyncRetryPolicy httpRetryPolicy)
        : this(logger, configLoder, scanner, client, rateLimitedExecutor, httpRetryPolicy, null, null)
    {
    }

    internal FullSyncAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoder,
        ThreadScanner scanner,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        AsyncRetryPolicy httpRetryPolicy,
        LunariumScheduler? scheduler = null,
        IDataCenterHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("FullSyncJob");
        _configLoader = configLoder;
        _scanner = scanner;
        _client = client;
        _rateLimitedExecutor = rateLimitedExecutor;
        _httpRetryPolicy = httpRetryPolicy;
        _scheduler = scheduler;
        _healthReporter = healthReporter ?? NullDataCenterHealthReporter.Instance;
    }

    public async Task ExecuteAsync()
    {
        await _healthReporter.RunScheduledJobAsync(
            _scheduler,
            async ctx =>
            {
                _logger.Info("定时扫描开始");
                var outcome = await _scanner.SyncScanWithOutcomeAsync(ScanMode.Incremental);
                ctx.SetSummary(outcome.Summary);

                if (!outcome.Success)
                {
                    ctx.MarkFailed(outcome.ErrorMessage, important: true);
                    return;
                }

                _logger.Info("定时扫描完成");
                await TrySendLogCardAsync(outcome.Report);
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromHours(2),
                GracePeriod = TimeSpan.FromMinutes(10),
                ImportantOnFailure = true,
            },
            fallbackJobId: JobName);
    }

    private async Task TrySendLogCardAsync(string report)
    {
        try
        {
            var logChannelId = _configLoader.Value.ResolveJobLogChannelId();
            if (logChannelId == 0)
            {
                _logger.Info("未配置任务报告频道（LogThreadId / LogChannelId），跳过推送");
                return;
            }

            if (_cacheLogChannel is not IMessageChannel || _cacheLogChannel.Id != logChannelId)
            {
                _cacheLogChannel = await _httpRetryPolicy.ExecuteAsync(
                    token => _rateLimitedExecutor.WriteAndWaitAsync(
                        async _ => await _client.GetChannelAsync(logChannelId),
                        token),
                    CancellationToken.None);
            }

            if (_cacheLogChannel is IMessageChannel logChannel)
            {
                var component = MessagePrefab.AnySuccess(report.Slice(3600, "..."), "### 定时扫描更新成功");
                await _httpRetryPolicy.ExecuteAsync(
                    token => _rateLimitedExecutor.WriteAndWaitAsync(
                        async _ => await logChannel.SendMessageAsync(
                            components: component,
                            allowedMentions: AllowedMentions.None),
                        token),
                    CancellationToken.None);
                _healthReporter.ResolveIncidentIfActive(
                    "Discord",
                    "job-log-notify",
                    "任务汇总日志推送已恢复正常");
            }
            else
            {
                _logger.Error("配置的日志频道 (ID: {LogChannelId}) 不是一个有效的文本或线程频道，无法发送日志！", logChannelId);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "推送定时扫描成功卡片失败（不影响任务状态）");
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Warning,
                "定时扫描日志推送失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "job-log-notify");
        }
    }
}
