using Discord;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.DataFetcher;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.OpenAPI;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.Scheduler;

/// <summary>
/// 每 10 分钟拉取一次各部署服务器的活跃线程，把配置频道内的帖子 ID 累积进脏集合。
/// <para>
/// 作为 Listener 的兜底：网络抖动/掉线导致漏事件时，只要帖子仍在活跃列表里，
/// 下一次轮询就会把它补进集合，周更扫描不会漏掉它。
/// </para>
/// </summary>
public class ActiveThreadPollJob : IAsyncJob
{
    internal const string JobName = "活跃帖追踪";

    private readonly ILogger _logger;
    private readonly DiscordSocketClient _client;
    private readonly DataCenterConfigLoader _configLoader;
    private readonly ThreadActivityTracker _tracker;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly RequestOptions _requestOptions;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly LunariumScheduler? _scheduler;
    private readonly IDataCenterHealthReporter _healthReporter;

    public ActiveThreadPollJob(
        ILogger logger,
        DiscordSocketClient client,
        DataCenterConfigLoader configLoader,
        ThreadActivityTracker tracker,
        RateLimitedExecutor rateLimitedExecutor,
        RequestOptions requestOptions,
        [FromKeyedServices("HttpPolicy")] AsyncRetryPolicy httpRetryPolicy)
        : this(logger, client, configLoader, tracker, rateLimitedExecutor, requestOptions, httpRetryPolicy, null, null)
    {
    }

    internal ActiveThreadPollJob(
        ILogger logger,
        DiscordSocketClient client,
        DataCenterConfigLoader configLoader,
        ThreadActivityTracker tracker,
        RateLimitedExecutor rateLimitedExecutor,
        RequestOptions requestOptions,
        AsyncRetryPolicy httpRetryPolicy,
        LunariumScheduler? scheduler = null,
        IDataCenterHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("ActiveThreadPollJob");
        _client = client;
        _configLoader = configLoader;
        _tracker = tracker;
        _rateLimitedExecutor = rateLimitedExecutor;
        _requestOptions = requestOptions;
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
                    var guildIds = _configLoader.ScanGuildIds;
                    var validChannels = _configLoader.ValidChannelSet;
                    var trackedThisRound = 0;
                    var scannedGuilds = 0;
                    var failedGuilds = 0;
                    string? firstError = null;

                    foreach (var guildId in guildIds)
                    {
                        var guild = _client.GetGuild(guildId);
                        if (guild is null)
                        {
                            _logger.Warning("⚠️ 活跃帖轮询跳过不存在的服务器: {GuildId}", guildId);
                            continue;
                        }

                        try
                        {
                            // 限速在重试内部：每次重试尝试都会重新排队取令牌
                            var activeThreads = await _httpRetryPolicy.ExecuteAsync(
                                token => _rateLimitedExecutor.WriteAndWaitAsync(
                                    async _ => await _client.GetAllActiveThreadsAsync(guild, _requestOptions),
                                    token),
                                CancellationToken.None);

                            scannedGuilds++;
                            foreach (var thread in activeThreads)
                            {
                                // 只关心配置中声明为有效扫描频道的帖子
                                if (!validChannels.Contains(thread.CategoryId ?? 0))
                                {
                                    continue;
                                }

                                _tracker.Add(thread.Id);
                                trackedThisRound++;
                            }
                        }
                        catch (Exception ex)
                        {
                            failedGuilds++;
                            firstError ??= $"{guildId}: {ex.GetType().Name}: {ex.Message}";
                            _logger.Error(ex, "❌ 活跃帖轮询拉取服务器 {GuildId} 失败", guildId);
                        }
                    }

                    await _tracker.FlushAsync();

                    var summary = $"服 {scannedGuilds}/{guildIds.Count} · 本轮 {trackedThisRound} 帖 · 脏集合 {_tracker.Count}"
                        + (failedGuilds > 0 ? $" · 失败 {failedGuilds}" : "");
                    ctx.SetSummary(summary);

                    if (failedGuilds > 0)
                    {
                        ctx.MarkFailed($"有 {failedGuilds}/{guildIds.Count} 个服务器活跃帖拉取失败: {firstError}", important: false);
                    }

                    _logger.Info("🔄 活跃帖轮询完成: 本轮 {RoundCount} 条, 集合总数 {TotalCount}, 成功 {Scanned}/{Total}, 失败 {Failed}",
                        trackedThisRound, _tracker.Count, scannedGuilds, guildIds.Count, failedGuilds);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "❌ 活跃帖轮询失败");
                    throw;
                }
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromMinutes(5),
                GracePeriod = TimeSpan.FromMinutes(3),
                ImportantOnFailure = false,
            },
            fallbackJobId: JobName);
    }
}
