using System.Net.Sockets;
using Discord;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.Database;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Rpc;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Net;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.DataProcess;

public partial class DataProcessService
{
    internal const int ConsecutiveFailureThreshold = 3;

    public readonly ILogger _logger;
    public readonly DataCenterConfigLoader _configLoader;
    private readonly DatabaseService _databaseService;
    private readonly DiscordSocketClient _discordSocketClient;
    private readonly HttpClient _httpClient;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly RequestOptions _requestOptions;
    private readonly AsyncRetryPolicy _httpRetryPolicy;
    private readonly AsyncRetryPolicy _dbRetryPolicy;
    private readonly IDataCenterHealthReporter _healthReporter;
    private readonly PendingWorkUpdateMessageTracker _pendingWorkUpdateMessages;
    private int _consecutiveFailures;

    public DataProcessService(
        ILogger logger,
        DataCenterConfigLoader configLoader,
        DatabaseService databaseService,
        DiscordSocketClient discordSocketClient,
        ProxyUrl? proxyUrl,
        RateLimitedExecutor rateLimitedExecutor,
        RequestOptions requestOptions,
        [FromKeyedServices("HttpPolicy")] AsyncRetryPolicy httpRetryPolicy,
        [FromKeyedServices("DbPolicy")] AsyncRetryPolicy dbRetryPolicy)
        : this(logger, configLoader, databaseService, discordSocketClient, proxyUrl, rateLimitedExecutor, requestOptions, httpRetryPolicy, dbRetryPolicy, null)
    {
    }

    internal DataProcessService(
        ILogger logger,
        DataCenterConfigLoader configLoader,
        DatabaseService databaseService,
        DiscordSocketClient discordSocketClient,
        ProxyUrl? proxyUrl,
        RateLimitedExecutor rateLimitedExecutor,
        RequestOptions requestOptions,
        AsyncRetryPolicy httpRetryPolicy,
        AsyncRetryPolicy dbRetryPolicy,
        IDataCenterHealthReporter? healthReporter = null,
        PendingWorkUpdateMessageTracker? pendingWorkUpdateMessages = null)
    {
        _logger = logger.ForContext("DataProcessService");
        _configLoader = configLoader;
        _databaseService = databaseService;
        _discordSocketClient = discordSocketClient;
        _httpClient = HttpClientConfig(proxyUrl);

        _rateLimitedExecutor = rateLimitedExecutor;
        _requestOptions = requestOptions;
        _httpRetryPolicy = httpRetryPolicy;
        _dbRetryPolicy = dbRetryPolicy;
        _healthReporter = healthReporter ?? NullDataCenterHealthReporter.Instance;
        _pendingWorkUpdateMessages = pendingWorkUpdateMessages ?? new PendingWorkUpdateMessageTracker();

        _logger.Info("✅ 数据处理服务已初始化。");
    }

    internal static bool IsDatabaseException(Exception ex)
    {
        Exception? current = ex;
        while (current is not null)
        {
            if (current is NpgsqlException or TimeoutException or SocketException)
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    internal void RecordProcessSuccess()
    {
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        _healthReporter.ResolveIncidentIfActive(
            "Database",
            "dataprocess-db",
            "实时数据处理数据库写入已恢复正常");
        _healthReporter.ResolveIncidentIfActive(
            "DataProcess",
            "dataprocess-errors",
            "实时数据处理已恢复正常");
    }

    internal void RecordProcessFailure(string operation, Exception ex)
    {
        if (IsDatabaseException(ex))
        {
            _healthReporter.ReportIncident(
                "Database",
                IncidentSeverity.Error,
                "实时数据处理数据库写入失败",
                $"操作 {operation}: {ex.GetType().Name}: {ex.Message}",
                "dataprocess-db");
            return;
        }

        var consecutive = Interlocked.Increment(ref _consecutiveFailures);
        if (consecutive >= ConsecutiveFailureThreshold)
        {
            _healthReporter.ReportIncident(
                "DataProcess",
                IncidentSeverity.Error,
                "实时数据处理连续失败",
                $"连续失败 {consecutive} 次，最近操作 {operation}: {ex.GetType().Name}: {ex.Message}",
                "dataprocess-errors");
        }
    }

    /// <summary>
    /// 配置 HTTP 客户端。
    /// 如果启用了代理, 则创建使用代理的客户端；否则创建默认客户端。
    /// 该客户端主要用于下载附件（如检查作品更新的 PNG 图片）。
    /// </summary>
    /// <param name="proxyUrl">代理配置，未启用时为 <see langword="null"/></param>
    /// <returns>配置好的 HttpClient 实例</returns>
    private static HttpClient HttpClientConfig(ProxyUrl? proxyUrl)
    {
        if (proxyUrl is not null)
        {
            return new HttpClient(new HttpClientHandler
            {
                Proxy = proxyUrl.ToWebProxy(),
                UseProxy = true
            });
        }
        else
        {
            return new HttpClient();
        }
    }
}
