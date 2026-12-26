using System.Collections.Concurrent;
using Discord;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Utils;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.Scheduler;

/// <summary>
/// 一个定时任务，负责执行数据分析、生成报告并通过 Components V2 消息推送到各服务器的 Dashboard 频道。
/// 支持多服务器独立推送，每个服务器接收各自的数据分析报告。
/// </summary>
public class AnalysisAsyncJob : IAsyncJob
{
    internal const string JobName = "每日分析";

    private readonly ILogger _logger;
    private readonly DataAnalysis _dataAnalysis;
    private readonly DiscordSocketClient _client;
    private readonly DataCenterConfigLoader _configLoader;
    private readonly ConcurrentDictionary<ulong, IMessageChannel> _dashboardChannelCache = new();
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly RequestOptions _requestOptions;
    private readonly LunariumScheduler? _scheduler;
    private readonly IDataCenterHealthReporter _healthReporter;

    public AnalysisAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoader,
        DataAnalysis dataAnalysis,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        RequestOptions requestOptions,
        [FromKeyedServices("HttpPolicy")] AsyncRetryPolicy httpRetryPolicy)
        : this(logger, configLoader, dataAnalysis, client, rateLimitedExecutor, requestOptions, httpRetryPolicy, null, null)
    {
    }

    internal AnalysisAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoader,
        DataAnalysis dataAnalysis,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        RequestOptions requestOptions,
        AsyncRetryPolicy httpRetryPolicy,
        LunariumScheduler? scheduler = null,
        IDataCenterHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("AnalysisJob");
        _configLoader = configLoader;
        _dataAnalysis = dataAnalysis;
        _client = client;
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
                _logger.Info("🚀 分析与报告推送任务开始执行...");
                var successfullyProcessedChannels = new ConcurrentBag<ulong>();

                try
                {
                    _logger.Info("📊 正在生成所有服务器的数据分析报告...");
                    var allReports = await _dataAnalysis.GenerateAllGuildReportsAsync();

                    if (!allReports.Any())
                    {
                        _logger.Warning("⚠️ 数据分析未生成任何报告，本次任务提前结束。");
                        ctx.SetSummary("无分析数据");
                        ctx.MarkFailed("数据分析未生成任何报告", important: false);
                        return;
                    }

                    _logger.Info("✅ 数据分析完成，共为 {Count} 个服务器生成报告", allReports.Count);
                    _logger.Info("📤 开始并发推送报告到各服务器的 Dashboard 频道...");

                    int succeededGuilds = 0;
                    int skippedGuilds = 0;
                    int failedGuilds = 0;
                    var failureMessages = new ConcurrentQueue<string>();

                    var pushTasks = allReports.Select(async kvp =>
                    {
                        var guildId = kvp.Key;
                        var reports = kvp.Value;
                        var taskLogger = _logger.ForContext($"Task: Guild-{guildId}");

                        try
                        {
                            if (!_configLoader.Value.GuildConfigs.TryGetValue(guildId, out var guildEntry) || guildEntry.Analysis is not { } guildConfig)
                            {
                                taskLogger.Warning("⚠️ 服务器 {GuildId} 缺少 Analysis 配置，跳过推送", guildId);
                                Interlocked.Increment(ref skippedGuilds);
                                return;
                            }

                            var dashboardChannelId = guildConfig.DashboardChannelId;
                            taskLogger.Info("🎯 目标 Dashboard 频道: {ChannelId}", dashboardChannelId);

                            var dashboardChannel = await GetOrCacheDashboardChannelAsync(dashboardChannelId, taskLogger);
                            if (dashboardChannel is null)
                            {
                                taskLogger.Warning("⚠️ 无法获取 Dashboard 频道 {ChannelId}，跳过推送", dashboardChannelId);
                                Interlocked.Increment(ref failedGuilds);
                                failureMessages.Enqueue($"{guildId}: 无法获取 Dashboard 频道 {dashboardChannelId}");
                                return;
                            }

                            taskLogger.Info("🔄 正在将报告转换为 Components V2 格式...");
                            var reportDict = DisplayReportBuilder.BuildForumReports(reports);
                            var sortedReports = SortReportsByOrder(reportDict);

                            if (sortedReports.Count == 0)
                            {
                                taskLogger.Warning("⚠️ 未生成任何报告卡片，跳过推送");
                                Interlocked.Increment(ref skippedGuilds);
                                return;
                            }

                            taskLogger.Info("📝 已生成 {Count} 张报告卡片，开始发送...", sortedReports.Count);

                            var sentMessages = new List<(string Category, string JumpUrl)>();
                            foreach (var (categoryName, component) in sortedReports)
                            {
                                var sentMessage = await _httpRetryPolicy.ExecuteAsync(
                                    token => _rateLimitedExecutor.WriteAndWaitAsync(
                                        async _ => await dashboardChannel.SendMessageAsync(
                                            components: component,
                                            allowedMentions: AllowedMentions.None,
                                            options: _requestOptions),
                                        token),
                                    CancellationToken.None);
                                sentMessages.Add((categoryName, sentMessage.GetJumpUrl()));
                            }

                            taskLogger.Info("✅ 成功发送 {Count} 条报告卡片", sentMessages.Count);

                            await SendSummaryMessageAsync(dashboardChannel, sentMessages, taskLogger);

                            successfullyProcessedChannels.Add(dashboardChannelId);
                            Interlocked.Increment(ref succeededGuilds);
                            taskLogger.Info("🎉 服务器 {GuildId} 的报告推送完成！", guildId);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failedGuilds);
                            failureMessages.Enqueue($"{guildId}: {ex.GetType().Name}: {ex.Message}");
                            taskLogger.Error(ex, "❌ 向服务器 {GuildId} 推送报告时发生严重错误", guildId);
                        }
                    });

                    await Task.WhenAll(pushTasks);
                    _logger.Info("✅ 所有服务器的推送任务均已执行完毕");

                    if (failedGuilds > 0)
                    {
                        failureMessages.TryPeek(out var firstError);
                        ctx.SetSummary($"成功 {succeededGuilds}/{allReports.Count} 服 · 失败 {failedGuilds}");
                        ctx.MarkFailed($"有 {failedGuilds}/{allReports.Count} 个服务器报告推送失败: {firstError}", important: true);
                    }
                    else
                    {
                        ctx.SetSummary($"成功 {succeededGuilds}/{allReports.Count} 服" + (skippedGuilds > 0 ? $" · 跳过 {skippedGuilds}" : ""));
                    }
                }
                catch (Exception ex)
                {
                    _logger.Critical(ex, "💥 AnalysisJob 在主执行流程中发生严重异常，任务可能未完成");
                    throw;
                }
                finally
                {
                    CleanupFailedChannelsFromCache(successfullyProcessedChannels);
                    _logger.Info("🏁 分析与报告推送任务执行结束");
                }
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromMinutes(20),
                GracePeriod = TimeSpan.FromMinutes(5),
                ImportantOnFailure = true,
            },
            fallbackJobId: JobName);
    }

    private async Task<IMessageChannel?> GetOrCacheDashboardChannelAsync(ulong channelId, ILogger logger)
    {
        if (_dashboardChannelCache.TryGetValue(channelId, out var cachedChannel))
        {
            logger.Debug("✅ 从缓存中获取频道 {ChannelId}", channelId);
            return cachedChannel;
        }

        logger.Debug("🔍 频道 {ChannelId} 不在缓存中，尝试通过 API 获取...", channelId);
        var channel = await _httpRetryPolicy.ExecuteAsync(
            token => _rateLimitedExecutor.WriteAndWaitAsync(
                async _ => await _client.GetChannelAsync(channelId),
                token),
            CancellationToken.None);

        if (channel is IMessageChannel messageChannel)
        {
            if (_dashboardChannelCache.TryAdd(channelId, messageChannel))
            {
                logger.Info("✅ 成功获取频道 {ChannelId} 并已添加到缓存", channelId);
            }
            return messageChannel;
        }

        logger.Warning("⚠️ 频道 {ChannelId} 不是有效的 IMessageChannel", channelId);
        return null;
    }

    private List<(string Category, MessageComponent Component)> SortReportsByOrder(Dictionary<string, MessageComponent> reportDict)
    {
        return reportDict.Keys
            .OrderBy(key => key == "总概览" ? -1 : _configLoader.Value.ChannelOrder.GetValueOrDefault(key, int.MaxValue))
            .Select(key => (key, reportDict[key]))
            .ToList();
    }

    private async Task SendSummaryMessageAsync(
        IMessageChannel channel,
        List<(string Category, string JumpUrl)> sentMessages,
        ILogger logger)
    {
        logger.Info("📋 正在构建并发送摘要信息...");

        var currentTime = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var summaryComponent = DisplayReportBuilder.BuildSummaryIndex(currentTime, sentMessages);

        await _httpRetryPolicy.ExecuteAsync(
            token => _rateLimitedExecutor.WriteAndWaitAsync(
                async _ => await channel.SendMessageAsync(
                    components: summaryComponent,
                    allowedMentions: AllowedMentions.None,
                    options: _requestOptions),
                token),
            CancellationToken.None);
        logger.Info("✅ 摘要信息发送成功！");
    }

    private void CleanupFailedChannelsFromCache(ConcurrentBag<ulong> successfulChannels)
    {
        _logger.Info("🧹 开始清理无效的 Dashboard 频道缓存...");

        var successSet = new HashSet<ulong>(successfulChannels);
        int removedCount = 0;

        foreach (var cachedChannelId in _dashboardChannelCache.Keys)
        {
            if (!successSet.Contains(cachedChannelId))
            {
                if (_dashboardChannelCache.TryRemove(cachedChannelId, out _))
                {
                    _logger.Info("🗑️ 已从缓存中移除无效或处理失败的频道: {ChannelId}", cachedChannelId);
                    removedCount++;
                }
            }
        }

        _logger.Info("✅ 缓存清理完成，共移除 {Count} 个频道", removedCount);
    }
}
