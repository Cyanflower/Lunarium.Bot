using System.Net.Sockets;
using System.Reflection;
using Discord;
using Discord.Interactions;
using Discord.Net;
using Discord.WebSocket;
using Lunarium.Bot.DataCenter.AppInteractionService;
using Lunarium.Bot.DataCenter.Database;
using Lunarium.Bot.DataCenter.DataFetcher;
using Lunarium.Bot.DataCenter.DataProcess;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Rpc;
using Lunarium.Bot.DataCenter.Scheduler;
using Lunarium.Bot.DataCenter.UrlSignedInfoCache;
using Lunarium.Bot.DataCenter.Utils;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Net;
using Lunarium.Logging;
using Lunarium.Logging.Extensions;
using Lunarium.Scheduler;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Polly;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter;

public class DataCenterBotService : IHostedService
{
    private readonly string _token;
    private readonly ILogger _logger;
    private readonly IServiceProvider _privateServices;
    private readonly DataCenterConfigLoader _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly InteractionService _interactions;
    private readonly DiscordLogAdapter _discordLogAdapter;
    private readonly Notifier _notifier;
    private readonly CommandSynchronizer _commandSynchronizer;
    private readonly HealthMonitor _healthMonitoring;
    private readonly IDataCenterHealthReporter _healthReporter;
    private readonly DataCenterRpcServer _rpcServer;
    private readonly Listener _listener;
    private readonly LunariumScheduler _scheduler;
    private readonly UrlSignedInfoCacheSyncAsyncJob _urlSignedInfoCacheSyncAsyncJob;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private bool _isFirstTime = true;

    public DataCenterBotService(ILogger runtimeRootLogger, ProxyUrl? proxyUrl)
    {
        _logger = runtimeRootLogger.ForContext(LogConfigurator.RootContext);
        _logger.Info("初始化 DataCenterBotService...");

        _privateServices = ConfigurePrivateServices(proxyUrl, _logger);
        try
        {
            _configLoader = _privateServices.GetRequiredService<DataCenterConfigLoader>();
            _token = _configLoader.Value.DeployerConfig.ResolveRequiredBotToken(
                DataCenterConfig.DefaultBotTokenEnvVar,
                _logger);

            _client = _privateServices.GetRequiredService<DiscordSocketClient>();
            _interactions = _privateServices.GetRequiredService<InteractionService>();
            _discordLogAdapter = _privateServices.GetRequiredService<DiscordLogAdapter>();
            _notifier = _privateServices.GetRequiredService<Notifier>();
            _commandSynchronizer = _privateServices.GetRequiredService<CommandSynchronizer>();
            _healthMonitoring = _privateServices.GetRequiredService<HealthMonitor>();
            _healthReporter = _privateServices.GetRequiredService<IDataCenterHealthReporter>();
            _rpcServer = _privateServices.GetRequiredService<DataCenterRpcServer>();
            _listener = _privateServices.GetRequiredService<Listener>();
            _scheduler = _privateServices.GetRequiredService<LunariumScheduler>();
            _urlSignedInfoCacheSyncAsyncJob = _privateServices.GetRequiredService<UrlSignedInfoCacheSyncAsyncJob>();
            _rateLimitedExecutor = _privateServices.GetRequiredService<RateLimitedExecutor>();
        }
        catch
        {
            (_privateServices as IDisposable)?.Dispose();
            throw;
        }

        _logger.Info("✅ DataCenterBotService 初始化完成。");
    }

    private IServiceProvider ConfigurePrivateServices(ProxyUrl? proxyUrl, ILogger logger)
    {
        _logger.Info("配置 DataCenterBotService 的私有服务容器...");

        var services = new ServiceCollection()
            .AddDiscordSocketClient(proxyUrl, config =>
            {
                // 不要用 GatewayIntents.All：应用无 GATEWAY_PRESENCE 权限，重连 IDENTIFY 会被 4014 拒绝。
                config.GatewayIntents =
                    GatewayIntents.AllUnprivileged
                    | GatewayIntents.GuildMembers
                    | GatewayIntents.MessageContent;

                // 显式关闭内置重试（AlwaysRetry 超时后可能空转），统一交给 Polly HttpPolicy。
                config.DefaultRetryMode = RetryMode.AlwaysFail;
            })
            .AddSingleton<DataCenterConfigLoader>()
            .AddSingleton<ConfigLoader<DataCenterConfig>>(provider =>
                provider.GetRequiredService<DataCenterConfigLoader>());

        return RegisterDataCenterCoreServices(services, logger, proxyUrl).BuildServiceProvider();
    }

    internal static IServiceCollection RegisterDataCenterCoreServices(
        IServiceCollection services,
        ILogger logger,
        ProxyUrl? proxyUrl = null)
    {
        return services
            // ==================== 基础设施与 Framework 标准件 ====================
            .AddSingleton(logger)
            .AddInteractionService()
            .AddDiscordLogAdapter()
            .AddStatusNotifier()
            .AddCommandSynchronizer()
            .AddHealthMonitor<DataCenterConfig>()
            .AddSingleton<IDataCenterHealthReporter>(sp =>
                new DataCenterHealthReporter(sp.GetRequiredService<HealthMonitor>()))
            .AddSingleton(provider => CreateRateLimitedExecutor(provider, logger))
            .AddSingleton(_ => RequestOptionsConfig())
            .AddKeyedSingleton("HttpPolicy", CreateHttpRetryPolicy(logger))
            .AddKeyedSingleton("DbPolicy", CreateDbRetryPolicy(logger))
            // ==================== 核心数据与业务服务 ====================
            .AddSingleton<PendingWorkUpdateMessageTracker>()
            .AddSingleton<DatabaseService>()
            .AddSingleton(provider => new DataProcessService(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<DatabaseService>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                proxyUrl,
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<RequestOptions>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("DbPolicy"),
                provider.GetRequiredService<IDataCenterHealthReporter>(),
                provider.GetRequiredService<PendingWorkUpdateMessageTracker>()))
            .AddSingleton(provider => new UrlSignedInfoCacheService(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton(provider => new ThreadActivityTracker(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton(provider => new ThreadScanner(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<DataProcessService>(),
                provider.GetRequiredService<DatabaseService>(),
                provider.GetRequiredService<ThreadActivityTracker>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<RequestOptions>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton<MembersScanner>()
            .AddSingleton(provider => new Listener(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<DataProcessService>(),
                provider.GetRequiredService<ThreadActivityTracker>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton<DataAnalysis>()
            // ==================== 内部 HTTP RPC ====================
            .AddSingleton<IWorkUpdateService>(provider => new WorkUpdateService(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DatabaseService>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("DbPolicy"),
                provider.GetRequiredService<IDataCenterHealthReporter>(),
                provider.GetRequiredService<PendingWorkUpdateMessageTracker>()))
            .AddSingleton(provider => new DataCenterRpcServer(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<DataCenterConfig>>(),
                provider.GetRequiredService<IWorkUpdateService>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            // ==================== 定时任务与调度器 ====================
            .AddSingleton(provider => new AnalysisAsyncJob(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<DataAnalysis>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<RequestOptions>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton(provider => new FullSyncAsyncJob(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<ThreadScanner>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton(provider => new FullDeepSyncAsyncJob(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<ThreadScanner>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton(provider => new ActiveThreadPollJob(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<ThreadActivityTracker>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<RequestOptions>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton(provider => new SyncMembersAndRolesJob(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<MembersScanner>(),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton(provider => new UrlSignedInfoCacheSyncAsyncJob(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<DatabaseService>(),
                provider.GetRequiredService<UrlSignedInfoCacheService>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("DbPolicy"),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton(provider => new UrlSignedInfoCacheCheckAsyncJob(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DataCenterConfigLoader>(),
                provider.GetRequiredService<DatabaseService>(),
                provider.GetRequiredService<UrlSignedInfoCacheService>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<RequestOptions>(),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("HttpPolicy"),
                provider.GetRequiredKeyedService<AsyncRetryPolicy>("DbPolicy"),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<IDataCenterHealthReporter>()))
            .AddSingleton<LunariumScheduler>(provider =>
                new LunariumScheduler(provider, logger.ToMicrosoftLogger("Scheduler")));
    }

    internal static RateLimitedExecutor CreateRateLimitedExecutor(IServiceProvider provider, ILogger logger) =>
        RateLimitedExecutor.CreateSmoothPerRequest(
            concurrency: 20,
            qps: 45,
            channelSize: 8192,
            onError: ex =>
            {
                logger.Error(ex, "限速器内部异常");
                // 延迟解析避免与 HealthFallbackSink -> IOpsAlertNotifier -> RateLimitedExecutor 形成 DI 循环依赖。
                provider.GetService<IDataCenterHealthReporter>()?.ReportIncident(
                    "Discord",
                    IncidentSeverity.Error,
                    "DataCenter 限速器内部异常",
                    $"{ex.GetType().Name}: {ex.Message}",
                    "rate-limiter");
            });

    internal static void ConfigureSchedulerJobs(LunariumScheduler scheduler, bool enableUrlRefreshJob = true)
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        scheduler.ScheduleWeeklyAsync<FullSyncAsyncJob>(dayOfWeek: DayOfWeek.Tuesday, hour: 3, minute: 0, name: FullSyncAsyncJob.JobName, timeZone: timeZone);
        scheduler.ScheduleMonthlyAsync<FullDeepSyncAsyncJob>(day: 25, hour: 4, minute: 0, name: FullDeepSyncAsyncJob.JobName, timeZone: timeZone);
        // 06:30 与每日 06:00 R2 全库备份错峰
        scheduler.ScheduleDailyAsync<AnalysisAsyncJob>(hour: 6, minute: 30, name: AnalysisAsyncJob.JobName, timeZone: timeZone);
        scheduler.ScheduleDailyAsync<SyncMembersAndRolesJob>(hour: 2, minute: 0, name: SyncMembersAndRolesJob.JobName, timeZone: timeZone);
        scheduler.ScheduleIntervalAsync<ActiveThreadPollJob>(10, ActiveThreadPollJob.JobName, timeZone: timeZone);

        if (enableUrlRefreshJob)
        {
            scheduler.ScheduleDailyAsync<UrlSignedInfoCacheSyncAsyncJob>(hour: 5, minute: 0, name: UrlSignedInfoCacheSyncAsyncJob.JobName, timeZone: timeZone);
            scheduler.ScheduleHourlyAsync<UrlSignedInfoCacheCheckAsyncJob>(minute: 40, name: UrlSignedInfoCacheCheckAsyncJob.JobName, timeZone: timeZone);
        }
    }

    public static RequestOptions RequestOptionsConfig() => new()
    {
        Timeout = 60 * 1000,
        RetryMode = RetryMode.AlwaysFail,
    };

    private static AsyncRetryPolicy CreateHttpRetryPolicy(ILogger logger)
    {
        return Policy
            .Handle<HttpException>(ex => (int)ex.HttpCode != 404 && (int)ex.HttpCode != 403 && (int)ex.HttpCode != 400)
            .Or<HttpRequestException>()
            .Or<TaskCanceledException>(ex => ex.InnerException is TimeoutException)
            .Or<TimeoutException>()
            .Or<Newtonsoft.Json.JsonReaderException>()
            .WaitAndRetryAsync(
                retryCount: 3,
                sleepDurationProvider: attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
                onRetry: (exception, timespan, attempt, _) =>
                {
                    var errorType = exception is HttpException httpEx
                        ? $"HttpException (StatusCode: {httpEx.HttpCode})"
                        : exception.GetType().Name;

                    logger.Warning(
                        "⚠️ HTTP 请求失败 ({ErrorType}), 将在 {Seconds:F1} 秒后进行第 {Attempt}/3 次重试",
                        errorType,
                        timespan.TotalSeconds,
                        attempt);
                });
    }

    private static AsyncRetryPolicy CreateDbRetryPolicy(ILogger logger)
    {
        return Policy
            .Handle<NpgsqlException>(ex => ex.IsTransient)
            .Or<TimeoutException>()
            .Or<SocketException>()
            .WaitAndRetryAsync(
                retryCount: 3,
                sleepDurationProvider: attempt =>
                    TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 100)),
                onRetry: (_, timespan, attempt, _) =>
                {
                    logger.Warning(
                        "⚠️ 数据库操作失败, 将在 {Seconds:F2} 秒后进行第 {Attempt}/3 次重试",
                        timespan.TotalSeconds,
                        attempt);
                });
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.Info("启动 DataCenterBotService...");

        _client.Log += _discordLogAdapter.Handle;
        _client.Ready += ReadyAsync;
        _client.InteractionCreated += HandleInteractionAsync;
        _client.MessageReceived += HandleMessageCommandAsync;

        await _interactions.AddModulesAsync(Assembly.GetEntryAssembly(), _privateServices);
        _logger.Info("斜杠命令模块已加载。");

        await _client.LoginAsync(TokenType.Bot, _token);
        await _client.StartAsync();

        _logger.Info("DataCenterBotService 已启动，等待连接完成...");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Info("正在停止 DataCenterBotService...");

        // 先向 HealthMonitor 优雅停机报备，避免停机排空期间误报 BotOffline
        await _healthMonitoring.StopReportingAsync("GracefulShutdown", CancellationToken.None);

        // 停止内部 RPC 监听并排空在途请求
        await _rpcServer.StopAsync(CancellationToken.None);

        // 先停调度器阻止新任务向即将释放的限速器/容器提交 REST 请求
        _scheduler.Stop();

        _client.Log -= _discordLogAdapter.Handle;
        _client.Ready -= ReadyAsync;
        _client.InteractionCreated -= HandleInteractionAsync;
        _client.MessageReceived -= HandleMessageCommandAsync;

        _healthMonitoring.RemoveConnectEventHandler();
        _listener.RemoveEventHandlers();

        await _scheduler.DisposeAsync();
        await _client.StopAsync();

        // 先排空限速器（最多 30 秒），避免容器释放时仍在飞的 REST 调用被强断
        await _rateLimitedExecutor.DisposeAsync();

        if (_privateServices is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }

        _logger.Info("✅ DataCenterBotService 已停止。");
    }

    private async Task ReadyAsync()
    {
        var wasFirstTime = _isFirstTime;
        try
        {
            _logger.Info(
                "🎉 Bot 已就绪！已连接为: {Username}#{Discriminator}",
                _client.CurrentUser.Username,
                _client.CurrentUser.Discriminator);

            if (_isFirstTime)
            {
                var enableUrlRefreshJob = _configLoader.Value.EnableUrlRefreshJob;
                _logger.Info("⚙️ 正在配置定时任务调度器（EnableUrlRefreshJob={EnableUrlRefreshJob}）...", enableUrlRefreshJob);
                ConfigureSchedulerJobs(_scheduler, enableUrlRefreshJob);
                _scheduler.Start();
                _logger.Info("✅ 定时任务已配置完成。\n{Jobs}", _scheduler.GetAllJobsInfo());

                // 等待调度器计算初始 NextRun，确保首次健康注册携带完整的 InitialJobs
                var waitDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
                while (DateTimeOffset.UtcNow < waitDeadline)
                {
                    var jobs = _scheduler.GetJobs();
                    if (jobs.Count > 0 && jobs.All(j => j.NextRun is not null))
                    {
                        break;
                    }

                    await Task.Delay(20);
                }

                _healthReporter.RegisterScheduledJobs(_scheduler, TimeSpan.FromMinutes(5));
                _listener.AddEventHandlers();
                _healthMonitoring.AddConnectEventHandler();
                try
                {
                    _rpcServer.Start();
                    _healthReporter.ResolveIncidentIfActive(
                        "Rpc",
                        "rpc-server-start",
                        "DataCenter 内部 RPC 服务端启动已恢复正常");
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "DataCenter 内部 RPC 服务端启动失败");
                    _healthReporter.ReportIncident(
                        "Rpc",
                        IncidentSeverity.Critical,
                        "DataCenter 内部 RPC 服务端启动失败",
                        $"{ex.GetType().Name}: {ex.Message}",
                        "rpc-server-start");
                }

                _isFirstTime = false;

                var guildIds = _configLoader.DeployGuildIds.ToList();
                await _commandSynchronizer.SyncCommandsToDeployGuildsAsync(guildIds);

                // 启动时立即重建一次桶计划，失败不阻断登录通知。
                if (_configLoader.Value.EnableUrlRefreshJob)
                {
                    try
                    {
                        await _urlSignedInfoCacheSyncAsyncJob.ExecuteAsync();
                        _healthReporter.ResolveIncidentIfActive(
                            "Cache",
                            "startup-url-cache-sync",
                            "启动时 URL 签名缓存重建已恢复正常");
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "启动时重建 URL 签名缓存失败，继续发送登录通知");
                        _healthReporter.ReportIncident(
                            "Cache",
                            IncidentSeverity.Error,
                            "启动时重建 URL 签名缓存失败",
                            $"{ex.GetType().Name}: {ex.Message}",
                            "startup-url-cache-sync");
                    }
                }
                else
                {
                    _logger.Info("已禁用 24h Discord URL 刷新任务（EnableUrlRefreshJob=false），跳过启动时 URL 签名缓存同步");
                }

                await _notifier.SendLoginNotificationAsync(
                    _configLoader.Value.DeployerConfig.LogChannelId,
                    guildIds);
            }
            else
            {
                await _notifier.ReConnect(
                    _configLoader.Value.DeployerConfig.PrimaryMaintainerId,
                    _healthMonitoring);
            }

            _healthReporter.ResolveIncidentIfActive(
                "Lifecycle",
                "ready-init",
                "DataCenterBot 就绪初始化已恢复正常");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "ReadyAsync 出现异常");
            _healthReporter.ReportIncident(
                "Lifecycle",
                IncidentSeverity.Error,
                wasFirstTime ? "DataCenterBot 首次就绪初始化失败" : "DataCenterBot 重连就绪处理失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "ready-init");
        }
    }

    private async Task HandleMessageCommandAsync(SocketMessage message)
    {
        try
        {
            await _commandSynchronizer.HandleMessageAsync(
                message,
                _configLoader.Value.DeployerConfig.GetMaintainerIds(),
                _configLoader.DeployGuildIds.ToList());
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理文本消息命令失败");
        }
    }

    private async Task HandleInteractionAsync(SocketInteraction interaction)
    {
        try
        {
            var context = new SocketInteractionContext(_client, interaction);
            var result = await _interactions.ExecuteCommandAsync(context, _privateServices);

            if (!result.IsSuccess)
            {
                _logger.Warning(
                    "交互执行失败: Type={Type}, Error={Error}, Reason={Reason}",
                    interaction.Type,
                    result.Error,
                    result.ErrorReason ?? "(none)");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理交互时发生错误");
        }
    }
}
