using Discord;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.Database;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.UrlSignedInfoCache;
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

public class UrlSignedInfoCacheSyncAsyncJob : IAsyncJob
{
    internal const string JobName = "Url缓存同步";

    private readonly ILogger _logger;
    private readonly DatabaseService _databaseService;
    private readonly UrlSignedInfoCacheService _urlSignedInfoCacheService;
    private readonly DataCenterConfigLoader _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly AsyncRetryPolicy _dbRetryPolicy;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly LunariumScheduler? _scheduler;
    private readonly IDataCenterHealthReporter _healthReporter;
    private IChannel? _cacheLogChannel;

    public UrlSignedInfoCacheSyncAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoder,
        DatabaseService databaseService,
        UrlSignedInfoCacheService urlSignedInfoCacheService,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        [FromKeyedServices("DbPolicy")] AsyncRetryPolicy dbRetryPolicy,
        [FromKeyedServices("HttpPolicy")] AsyncRetryPolicy httpRetryPolicy)
        : this(logger, configLoder, databaseService, urlSignedInfoCacheService, client, rateLimitedExecutor, dbRetryPolicy, httpRetryPolicy, null, null)
    {
    }

    internal UrlSignedInfoCacheSyncAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoder,
        DatabaseService databaseService,
        UrlSignedInfoCacheService urlSignedInfoCacheService,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        AsyncRetryPolicy dbRetryPolicy,
        AsyncRetryPolicy httpRetryPolicy,
        LunariumScheduler? scheduler = null,
        IDataCenterHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("UrlSignedInfoCacheSyncJob");
        _configLoader = configLoder;
        _databaseService = databaseService;
        _urlSignedInfoCacheService = urlSignedInfoCacheService;
        _client = client;
        _rateLimitedExecutor = rateLimitedExecutor;
        _dbRetryPolicy = dbRetryPolicy;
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
                try
                {
                    _logger.Info("URL同步开始");
                    List<Models.UrlSignedInfo> queryResult;
                    try
                    {
                        queryResult = await _dbRetryPolicy.ExecuteAsync(async () =>
                            await _databaseService.GetAllUrlInfoAsync());
                        _healthReporter.ResolveIncidentIfActive(
                            "Database",
                            "db-url-cache-sync",
                            "URL 签名全量同步查询已恢复正常");
                    }
                    catch (Exception ex)
                    {
                        _healthReporter.ReportIncident(
                            "Database",
                            IncidentSeverity.Error,
                            "URL 签名全量同步查询失败",
                            $"{ex.GetType().Name}: {ex.Message}",
                            "db-url-cache-sync");
                        throw;
                    }

                    _urlSignedInfoCacheService.DailySync(queryResult);
                    _healthReporter.ResolveIncidentIfActive(
                        "Cache",
                        "startup-url-cache-sync",
                        "URL 签名缓存重建已恢复正常");

                    ctx.SetSummary($"同步 {queryResult.Count} 条 URL 签名计划");
                    _logger.Info("URL同步完成");

                    await TrySendLogCardAsync(_urlSignedInfoCacheService.GetPlanStatistics());
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "UrlSignedInfoCacheSyncJob 执行时发生未处理的异常:");
                    throw;
                }
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromMinutes(10),
                GracePeriod = TimeSpan.FromMinutes(5),
                ImportantOnFailure = true,
            },
            fallbackJobId: JobName);
    }

    private async Task TrySendLogCardAsync(string statistics)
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
                var component = MessagePrefab.AnySuccess(
                    statistics.Slice(3600, "..."),
                    "### 定时同步缓存更新成功");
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
            _logger.Warning(ex, "推送 URL 缓存同步成功卡片失败（不影响任务状态）");
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Warning,
                "Url缓存同步日志推送失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "job-log-notify");
        }
    }
}
