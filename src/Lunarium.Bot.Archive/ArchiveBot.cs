using Lunarium.Common.Net;
using Lunarium.Logging;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Framework;

using System.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Discord;
using Discord.Interactions;
using Discord.Net.Rest;
using Discord.Net.WebSockets;
using Discord.WebSocket;

// 项目内命名空间
using Lunarium.Bot.Archive.Health;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Archive.AppInteractionService;
using Lunarium.Bot.Archive.Archiver;
using ArchiveEngine = Lunarium.Bot.Archive.Archiver.Archiver;
using Lunarium.Bot.Archive.Notifier;
using Lunarium.Bot.Archive.Rpc;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Storage;

using FrameworkNotifier = Lunarium.Bot.Framework.Notifier;

namespace Lunarium.Bot.Archive;

public sealed class ArchiveBotService : IHostedService
{
    private const string DefaultBotTokenEnvVar = "ARCHIVE_BOT_TOKEN";

    private readonly string _token;
    private readonly ILogger _logger;
    private readonly IServiceProvider _privateServices;
    private readonly ConfigLoader<ArchiveConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly InteractionService _interactions;
    private readonly DiscordLogAdapter _discordLogAdapter;
    private readonly HealthMonitor _healthMonitoring;
    private readonly IArchiveHealthReporter _healthReporter;
    private readonly FrameworkNotifier _notifier;
    private readonly CommandSynchronizer _commandSynchronizer;
    private readonly ArchiverManager _archiverManager;
    private readonly ArchiveRpcServer _rpcServer;
    private bool _isFirstTime = true;
    
    // 构造函数
    public ArchiveBotService(ILogger logger, ProxyUrl? proxyUrl)
    {
        // 私有容器里的 logger 统一带 RootContext 前缀，各服务再拼自己的上下文
        _logger = logger.ForContext(LogConfigurator.RootContext);
        _logger.Info("初始化 ArchiveBot 服务...");
        // 构建私有DI容器
        _privateServices = ConfigurePrivateServices(_logger, proxyUrl);

        try
        {
            // 从私有容器中解析出核心服务以方便使用
            // ==== 核心部分 ====
            _configLoader = _privateServices.GetRequiredService<ConfigLoader<ArchiveConfig>>();
            _token = _configLoader.Value.DeployerConfig.ResolveRequiredBotToken(DefaultBotTokenEnvVar, _logger);

            _discordLogAdapter = _privateServices.GetRequiredService<DiscordLogAdapter>();
            _client = _privateServices.GetRequiredService<DiscordSocketClient>();
            _interactions = _privateServices.GetRequiredService<InteractionService>();
            _healthMonitoring = _privateServices.GetRequiredService<HealthMonitor>();
            _healthReporter = _privateServices.GetRequiredService<IArchiveHealthReporter>();
            _notifier = _privateServices.GetRequiredService<FrameworkNotifier>();
            _commandSynchronizer = _privateServices.GetRequiredService<CommandSynchronizer>();
            // ==== 业务部分 ====
            _archiverManager = _privateServices.GetRequiredService<ArchiverManager>();
            _rpcServer = _privateServices.GetRequiredService<ArchiveRpcServer>();
        }
        catch
        {
            (_privateServices as IDisposable)?.Dispose();
            throw;
        }

        _logger.Info("✅ ArchiveBot 服务初始化完成。");
    }

    internal static IServiceCollection RegisterArchiveCoreServices(
        IServiceCollection services,
        ILogger logger,
        string? storageDirectory = null)
    {
        static void ReportInfraError(
            IServiceProvider provider,
            string category,
            string title,
            Exception ex,
            string dedupeKey)
        {
            // 必须在回调执行体内延迟解析，避免与 IDiscordNotificationSender -> RateLimitedExecutor 形成 DI 循环依赖。
            provider.GetService<IArchiveHealthReporter>()?.ReportIncident(
                category,
                IncidentSeverity.Error,
                title,
                $"{ex.GetType().Name}: {ex.Message}",
                dedupeKey);
        }

        return services
            // ==== 核心部分 ====
            .AddSingleton(logger)
            .AddInteractionService()
            .AddDiscordLogAdapter()
            .AddStatusNotifier()
            .AddCommandSynchronizer()
            .AddHealthMonitor<ArchiveConfig>()
            .AddSingleton<IArchiveHealthReporter, ArchiveHealthReporter>()
            .AddSessionManager()
            // ==== 存储与限流 ====
            .AddSingleton(provider => new KeyValueStore(
                cacheNamespace: "archive-status-v2",
                storageDirectory: storageDirectory,
                logError: ex =>
                {
                    provider.GetRequiredService<ILogger>().Error(ex, "状态报告 KeyValueStore 异常");
                    ReportInfraError(provider, "Storage", "状态报告 KeyValueStore 异常", ex, "storage:archive-status");
                },
                allowCorruptRebuild: true))
            .AddSingleton(provider => RateLimitedExecutor.CreateSmoothPerRequest(
                concurrency: 20,
                qps: 45,
                channelSize: 4096,
                onError: ex =>
                {
                    provider.GetRequiredService<ILogger>().Error(ex, "归档限速器异常");
                    ReportInfraError(provider, "RateLimit", "归档限速器异常", ex, "ratelimit-executor");
                }))
            // ==== 业务部分 ====
            .AddSingleton(provider => new DocumentStore<PinnedMonitoringDocument>(
                documentName: "PinnedMonitoring",
                typeInfo: PinnedJsonContext.Default.PinnedMonitoringDocument,
                storageDirectory: storageDirectory,
                logError: ex =>
                {
                    provider.GetRequiredService<ILogger>().Error(ex, "置顶监控缓存持久化失败");
                    ReportInfraError(provider, "Storage", "置顶监控缓存持久化失败", ex, "storage:pinned-monitoring");
                },
                allowCorruptRebuild: true))
            .AddSingleton(provider => new DocumentStore<PriorityArchiveDocument>(
                documentName: "PriorityArchive",
                typeInfo: PriorityArchiveJsonContext.Default.PriorityArchiveDocument,
                storageDirectory: storageDirectory,
                logError: ex =>
                {
                    provider.GetRequiredService<ILogger>().Error(ex, "优先归档缓存持久化失败");
                    ReportInfraError(provider, "Storage", "优先归档缓存持久化失败", ex, "storage:priority-archive");
                },
                allowCorruptRebuild: true))
            .AddSingleton(provider => new DocumentStore<ThreadLockDocument>(
                documentName: "ThreadLock",
                typeInfo: ThreadLockJsonContext.Default.ThreadLockDocument,
                storageDirectory: storageDirectory,
                logError: ex =>
                {
                    provider.GetRequiredService<ILogger>().Error(ex, "临时锁帖缓存持久化失败");
                    ReportInfraError(provider, "Storage", "临时锁帖缓存持久化失败", ex, "storage:thread-lock");
                },
                allowCorruptRebuild: true))
            .AddSingleton<PriorityArchiveService>()
            .AddSingleton<ThreadLockService>()
            .AddSingleton<NotifierManager>(provider => new NotifierManager(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<ArchiveConfig>>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<KeyValueStore>(),
                provider.GetRequiredService<IArchiveHealthReporter>()))
            .AddSingleton<PinnedMonitoring>(provider => new PinnedMonitoring(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<ArchiveConfig>>(),
                provider.GetRequiredService<NotifierManager>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<DocumentStore<PinnedMonitoringDocument>>(),
                provider.GetRequiredService<IArchiveHealthReporter>()))
            .AddSingleton<ArchiveOperationService>(provider => new ArchiveOperationService(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<ArchiveConfig>>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<NotifierManager>(),
                provider.GetRequiredService<PinnedMonitoring>(),
                provider.GetRequiredService<PriorityArchiveService>(),
                provider.GetRequiredService<ThreadLockService>(),
                provider.GetRequiredService<IArchiveHealthReporter>()))
            .AddSingleton<IArchiveOperations>(provider => provider.GetRequiredService<ArchiveOperationService>())
            .AddSingleton<ArchiveEngine>(provider => new ArchiveEngine(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<ArchiveConfig>>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<RateLimitedExecutor>(),
                provider.GetRequiredService<NotifierManager>(),
                provider.GetRequiredService<PinnedMonitoring>(),
                provider.GetRequiredService<PriorityArchiveService>(),
                provider.GetRequiredService<ArchiveOperationService>(),
                provider.GetRequiredService<IArchiveHealthReporter>()))
            .AddSingleton<ArchiverManager>(provider => new ArchiverManager(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<ArchiveConfig>>(),
                provider.GetRequiredService<ArchiveEngine>(),
                provider.GetRequiredService<NotifierManager>(),
                provider.GetRequiredService<IArchiveHealthReporter>()))
            .AddSingleton<ArchiveRpcServer>(provider => new ArchiveRpcServer(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<ArchiveConfig>>(),
                provider.GetRequiredService<IArchiveOperations>(),
                provider.GetRequiredService<IArchiveHealthReporter>()));
    }

    // 封装的私有服务配置方法
    private IServiceProvider ConfigurePrivateServices(ILogger logger, ProxyUrl? proxyUrl)
    {
        _logger.Info("配置 ArchiveBot 的私有服务容器...");

        var services = new ServiceCollection()
            .AddSingleton<ConfigLoader<ArchiveConfig>>()
            // 保持默认意图（AllUnprivileged）：Discord 对「直接提及 Bot」的消息始终下发正文，
            // 所以 @Bot 文本命令不需要 MessageContent 特权意图；
            // 只有要读「未提及 Bot」的消息正文时才需要在开发者后台开启该意图
            .AddDiscordSocketClient(proxyUrl);

        return RegisterArchiveCoreServices(services, logger).BuildServiceProvider();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.Info("启动 ArchiveBot 服务...");

        // 注册事件处理器
        _client.Log += _discordLogAdapter.Handle;
        _client.Ready += ReadyAsync;
        _client.InteractionCreated += HandleInteractionAsync;
        // 消息命令
        _client.MessageReceived += HandleMessageCommandAsync;

        // 加载命令模块，使用私有DI容器
        await _interactions.AddModulesAsync(Assembly.GetEntryAssembly(), _privateServices);
        
        _logger.Info("斜杠命令模块已加载。");
        
        // 登录和启动
        await _client.LoginAsync(TokenType.Bot, _token);
        await _client.StartAsync();

        _logger.Info("ArchiveBot 服务已启动，等待连接完成...");
        
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Info("正在停止 ArchiveBot 服务...");

        // 取消所有事件订阅
        _client.Log -= _discordLogAdapter.Handle;
        _client.Ready -= ReadyAsync;
        _client.InteractionCreated -= HandleInteractionAsync;
        _client.MessageReceived -= HandleMessageCommandAsync;

        _healthMonitoring.RemoveConnectEventHandler();
        // 先向 HealthMonitor 报备优雅停机，确保后续排空期间进入 Restarting 宽限窗不误报失联。
        await _healthMonitoring.StopReportingAsync("GracefulShutdown");

        // 先停止 RPC 并排空在途请求，再停止归档与 Discord 客户端。
        await _rpcServer.StopAsync(CancellationToken.None);

        await _archiverManager.StopAsync(CancellationToken.None);

        await _client.StopAsync();

        // 释放私有服务容器
        if (_privateServices is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
        
        _logger.Info("✅ ArchiveBot 服务已停止。");
    }

    private async Task ReadyAsync()
    {
        try
        {
            _logger.Info("🎉 Bot 已就绪！已连接为: {Username}#{Discriminator}", _client.CurrentUser.Username, _client.CurrentUser.Discriminator);
            if (_isFirstTime == true)
            {
                // 先声明周期归档任务，再挂载连接事件并自动启动健康上报
                _archiverManager.RegisterHealthJobs();
                _healthMonitoring.AddConnectEventHandler();

                // 启动归档调度（内部会先启动通知器，再进入周期循环）
                await _archiverManager.StartAsync(CancellationToken.None);

                // 归档调度就绪后再开放内部 RPC，避免 RPC 先于归档链路可用。
                // RPC 启动失败不应阻断归档主流程与命令同步。
                try
                {
                    _rpcServer.Start();
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "启动内部 RPC 服务端失败，归档主流程继续运行");
                    _healthReporter.ReportIncident(
                        "Rpc",
                        IncidentSeverity.Critical,
                        "内部 RPC 服务端启动失败",
                        $"{ex.GetType().Name}: {ex.Message}",
                        "rpc-server-start");
                }

                _isFirstTime = false;

                // 首次登录：把已加载的斜杠命令同步到各部署服务器
                var guildIds = _configLoader.Value.GuildConfigs.Keys.ToList();
                await _commandSynchronizer.SyncCommandsToDeployGuildsAsync(guildIds);

                // 登录消息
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

        }
        catch (Exception ex)
        {
            _logger.Error(ex, "ReadyAsync 出现异常:");
        }

    }

    private async Task HandleMessageCommandAsync(SocketMessage message)
    {
        try
        {
            await _commandSynchronizer.HandleMessageAsync(
                message,
                _configLoader.Value.DeployerConfig.GetMaintainerIds(),
                _configLoader.Value.GuildConfigs.Keys.ToList());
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
                // InteractionService 对未匹配/解析失败不会主动响应，也不会抛异常；
                // 这里显式记录，避免出现"客户端报错但日志无输出"的情况。
                _logger.Warning("交互执行失败: Type={Type}, Error={Error}, Reason={Reason}",
                    interaction.Type, result.Error, result.ErrorReason ?? "(none)");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理交互时发生错误");
        }
    }
}