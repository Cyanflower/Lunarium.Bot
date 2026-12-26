using System.Collections.Concurrent;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.Database;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.UrlSignedInfoCache;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using Lunarium.Scheduler;
using Lunarium.Scheduler.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.Scheduler;

public class UrlSignedInfoCacheCheckAsyncJob : IAsyncJob
{
    internal const string JobName = "Url缓存检查";

    private readonly ILogger _logger;
    private readonly DatabaseService _databaseService;
    private readonly UrlSignedInfoCacheService _urlSignedInfoCacheService;
    private readonly DataCenterConfigLoader _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly RequestOptions _requestOptions;
    private readonly AsyncRetryPolicy _dbRetryPolicy;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly LunariumScheduler? _scheduler;
    private readonly IDataCenterHealthReporter _healthReporter;
    private readonly ConcurrentDictionary<ulong, IMessageChannel> _channelCache = new();

    public UrlSignedInfoCacheCheckAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoder,
        DatabaseService databaseService,
        UrlSignedInfoCacheService urlSignedInfoCacheService,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        RequestOptions requestOptions,
        [FromKeyedServices("HttpPolicy")] AsyncRetryPolicy httpRetryPolicy,
        [FromKeyedServices("DbPolicy")] AsyncRetryPolicy dbRetryPolicy)
        : this(logger, configLoder, databaseService, urlSignedInfoCacheService, client, rateLimitedExecutor, requestOptions, httpRetryPolicy, dbRetryPolicy, null, null)
    {
    }

    internal UrlSignedInfoCacheCheckAsyncJob(
        ILogger logger,
        DataCenterConfigLoader configLoder,
        DatabaseService databaseService,
        UrlSignedInfoCacheService urlSignedInfoCacheService,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        RequestOptions requestOptions,
        AsyncRetryPolicy httpRetryPolicy,
        AsyncRetryPolicy dbRetryPolicy,
        LunariumScheduler? scheduler = null,
        IDataCenterHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("UrlSignedInfoCacheCheckJob");
        _configLoader = configLoder;
        _databaseService = databaseService;
        _urlSignedInfoCacheService = urlSignedInfoCacheService;
        _client = client;
        _rateLimitedExecutor = rateLimitedExecutor;
        _requestOptions = requestOptions;
        _httpRetryPolicy = httpRetryPolicy;
        _dbRetryPolicy = dbRetryPolicy;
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
                    _logger.Info("定时检查URL签名过期开始");
                    UrlCheckResult checkResult = _urlSignedInfoCacheService.HourlyCheck();
                    var buckets = string.Join(",", checkResult.BucketIndices);

                    if (checkResult.UrlSigneds.Count == 0)
                    {
                        ctx.SetSummary($"桶 [{buckets}] · 待检查 0 条");
                        _logger.Info("本轮没有待处理的 URL（桶 [{Buckets}]），跳过", buckets);
                        return;
                    }

                    await CheckChannelCache(checkResult);

                    ConcurrentBag<(ulong threadId, Jsonb<List<string>> urls)> toDbData = new();
                    ConcurrentBag<UrlSignedInfo> toRequeue = new();

                    var getResultTask = checkResult.UrlSigneds.Select(info => Task.Run(async () =>
                    {
                        if (_channelCache.TryGetValue(info.ChannelId, out var channel))
                        {
                            try
                            {
                                var message = await _httpRetryPolicy.ExecuteAsync(
                                    token => _rateLimitedExecutor.WriteAndWaitAsync(
                                        async _ => await channel.GetMessageAsync(info.MessageId, options: _requestOptions),
                                        token),
                                    CancellationToken.None);

                                if (message is null)
                                {
                                    toDbData.Add((info.ChannelId, new Jsonb<List<string>>(null)));
                                    return;
                                }

                                List<string> imageAttachment = new();

                                if (message is SocketMessage socketMessage)
                                {
                                    imageAttachment = socketMessage.Attachments
                                        .Where(a => IsImageAttachment(a))
                                        .Select(a => a.Url)
                                        .ToList();
                                    imageAttachment.AddRange(socketMessage.Embeds
                                        .Where(embed => embed.Thumbnail is not null && (embed.Type == EmbedType.Image || embed.Type == EmbedType.Gifv))
                                        .Select(embed => embed.Thumbnail!.Value.Url)
                                        .ToList());
                                }
                                if (message is RestMessage restMessage)
                                {
                                    imageAttachment = restMessage.Attachments
                                        .Where(a => IsImageAttachment(a))
                                        .Select(a => a.Url)
                                        .ToList();
                                    imageAttachment.AddRange(restMessage.Embeds
                                        .Where(embed => embed.Thumbnail is not null && (embed.Type == EmbedType.Image || embed.Type == EmbedType.Gifv))
                                        .Select(embed => embed.Thumbnail!.Value.Url)
                                        .ToList());
                                }

                                if (imageAttachment.Count > 0 && !string.IsNullOrWhiteSpace(imageAttachment[0]))
                                {
                                    toDbData.Add((info.ChannelId, new Jsonb<List<string>>(imageAttachment)));
                                }
                                else
                                {
                                    toDbData.Add((info.ChannelId, new Jsonb<List<string>>(null)));
                                }
                            }
                            catch (Exception ex)
                            {
                                // 临时失败：不回写 null（否则下次 GetAllUrlInfoAsync 会把这条永久过滤掉），塞进下一个桶重试。
                                toRequeue.Add(info);
                                _logger.Error(ex, "❌ 处理频道消息时发生异常，本条已排入下一个桶重试 (ChannelId: {ChannelId}, MessageId: {MessageId})", info.ChannelId, info.MessageId);
                            }
                        }
                        else
                        {
                            toRequeue.Add(info);
                        }
                    }));

                    await Task.WhenAll(getResultTask);

                    var requeuedOk = _urlSignedInfoCacheService.RequeueToNextBucket(toRequeue);
                    var dbFailed = false;

                    try
                    {
                        await using var connection = _databaseService.GetConnection();
                        await connection.OpenAsync();
                        await _dbRetryPolicy.ExecuteAsync(async () =>
                        {
                            await using var transaction = (NpgsqlTransaction)await connection.BeginTransactionAsync();
                            try
                            {
                                await _databaseService.UpdateUrlInfoAsync(transaction, toDbData.ToList());
                                await transaction.CommitAsync();
                            }
                            catch
                            {
                                await transaction.RollbackAsync();
                                throw;
                            }
                        });

                        if (!toDbData.IsEmpty)
                        {
                            _healthReporter.ResolveIncidentIfActive(
                                "Database",
                                "db-url-cache-update",
                                "URL 签名缓存批量写库已恢复正常");
                        }
                    }
                    catch (Exception ex)
                    {
                        dbFailed = true;
                        _logger.Error(ex, "❌ 批量更新 URL 签名信息到数据库时发生错误，事务已回滚。涉及数据量: {Count}", toDbData.Count);
                        _healthReporter.ReportIncident(
                            "Database",
                            IncidentSeverity.Error,
                            "URL 签名缓存批量写库失败",
                            $"{ex.GetType().Name}: {ex.Message}",
                            "db-url-cache-update");
                        ctx.MarkFailed($"批量更新 URL 签名信息失败 ({toDbData.Count} 条): {ex.Message}", important: true);
                    }

                    if (!dbFailed && toDbData.IsEmpty && !toRequeue.IsEmpty)
                    {
                        ctx.MarkFailed(
                            $"本轮 {toRequeue.Count} 条 URL 全部获取失败（已{(requeuedOk ? "排入下一桶重试" : "无可用重试桶")}）",
                            important: false);
                    }

                    ctx.SetSummary($"桶 [{buckets}] · 待查 {checkResult.UrlSigneds.Count} · 更新 {toDbData.Count} · 重排 {toRequeue.Count}" + (!requeuedOk && !toRequeue.IsEmpty ? " (队列溢出)" : ""));
                    _logger.Info("定时检查URL签名过期完成");
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "UrlSignedInfoCacheCheckJob 执行时发生未处理的异常:");
                    throw;
                }
            },
            new HealthJobOptions
            {
                DisplayName = JobName,
                Timeout = TimeSpan.FromMinutes(20),
                GracePeriod = TimeSpan.FromMinutes(5),
                ImportantOnFailure = false,
            },
            fallbackJobId: JobName);
    }

    private async Task CheckChannelCache(UrlCheckResult urlCheckResult)
    {
        try
        {
            var distinct = urlCheckResult.UrlSigneds
                .Select(x => x.ChannelId)
                .Distinct()
                .Where(id => !_channelCache.ContainsKey(id))
                .ToList();

            List<ulong> needGetChannelIds = new();

            foreach (var id in distinct)
            {
                if (!_channelCache.ContainsKey(id))
                    needGetChannelIds.Add(id);
            }

            var getChannelTask = needGetChannelIds.Select(async id =>
            {
                try
                {
                    var channel = await _httpRetryPolicy.ExecuteAsync(
                        token => _rateLimitedExecutor.WriteAndWaitAsync(
                            async _ => await _client.GetChannelAsync(id, options: _requestOptions),
                            token),
                        CancellationToken.None);
                    if (channel is IMessageChannel messageChannel) _channelCache.TryAdd(channel.Id, messageChannel);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "❌ 获取 Discord 频道失败 (ChannelId: {ChannelId})，将跳过该频道的缓存检查。", id);
                }
            });

            await Task.WhenAll(getChannelTask);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "检查频道缓存失败");
        }
    }

    private bool IsImageAttachment(IAttachment attachment)
    {
        var imageExtensions = new[] { ".jpg", ".jpeg", ".png", ".gif", ".gifv", ".webp", ".bmp" };
        return imageExtensions.Any(ext =>
            attachment.Filename.ToLowerInvariant().EndsWith(ext));
    }
}
