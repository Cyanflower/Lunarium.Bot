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

/// <summary>
/// 月度全量深扫：对所有帖子执行一次完整深度扫描，用于兜底漏事件、
/// 归档后仅发生反应/编辑的漂移，以及增量扫描可能遗留的数据。
/// <para>由调度器在每月 25 号 04:00（Asia/Shanghai）触发。</para>
/// </summary>
public class FullDeepSyncAsyncJob : IAsyncJob
{
    internal const string JobName = "月度全量扫描";

    private readonly ILogger _logger;
    private readonly ThreadScanner _scanner;
    private readonly DiscordSocketClient _client;
    private readonly DataCenterConfigLoader _configLoader;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly LunariumScheduler? _scheduler;
    private readonly IDataCenterHealthReporter _healthReporter;
    private IChannel? _cacheLogChannel;

    public FullDeepSyncAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoader,
        ThreadScanner scanner,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        [FromKeyedServices("HttpPolicy")] AsyncRetryPolicy httpRetryPolicy)
        : this(logger, configLoader, scanner, client, rateLimitedExecutor, httpRetryPolicy, null, null)
    {
    }

    internal FullDeepSyncAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoader,
        ThreadScanner scanner,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        AsyncRetryPolicy httpRetryPolicy,
        LunariumScheduler? scheduler = null,
        IDataCenterHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("FullDeepSyncJob");
        _configLoader = configLoader;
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
                _logger.Info("月度全量扫描开始");
                var outcome = await _scanner.SyncScanWithOutcomeAsync(ScanMode.Full);
                ctx.SetSummary(outcome.Summary);

                if (!outcome.Success)
                {
                    ctx.MarkFailed(outcome.ErrorMessage, important: true);
                    return;
                }

                _logger.Info("月度全量扫描完成");
                await TrySendLogCardAsync(outcome.Report);
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromHours(6),
                GracePeriod = TimeSpan.FromMinutes(15),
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
                var component = MessagePrefab.AnySuccess(report.Slice(3600, "..."), "### 月度全量扫描更新成功");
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
                _logger.Error("配置的日志频道 (ID: {LogChannel}) 不是一个有效的文本或线程频道，无法发送日志！", logChannelId);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "推送月度全量扫描成功卡片失败（不影响任务状态）");
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Warning,
                "月度全量扫描日志推送失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "job-log-notify");
        }
    }
}
