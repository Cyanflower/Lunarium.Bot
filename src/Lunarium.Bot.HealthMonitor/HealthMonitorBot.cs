using System.Reflection;

using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.HealthMonitor.Alerting;
using Lunarium.Bot.HealthMonitor.Dashboard;
using Lunarium.Bot.HealthMonitor.HostMetrics;
using Lunarium.Bot.HealthMonitor.Ingress;
using Lunarium.Bot.HealthMonitor.Model;
using Lunarium.Bot.HealthMonitor.Probing;
using Lunarium.Bot.HealthMonitor.Registry;
using Lunarium.Common.Net;
using Lunarium.Common.Storage;
using Lunarium.Logging;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lunarium.Bot.HealthMonitor;

/// <summary>
/// <c>Lunarium.Bot.HealthMonitor</c> 宿主服务。采用双层 DI：
/// <list type="bullet">
///   <item>Host 容器（<see cref="Program"/>）：只放日志与 Host 选项。</item>
///   <item>私有容器（<see cref="ConfigurePrivateServices"/>）：配置、注册表、HTTP 接入、巡检器、展示板、告警器、Discord 客户端等。</item>
/// </list>
/// </summary>
public sealed class HealthMonitorBotService : IHostedService
{
    private const string DefaultBotTokenEnvVar = "HEALTHMONITOR_BOT_TOKEN";

    private readonly string _token;
    private readonly ILogger _logger;
    private readonly IServiceProvider _privateServices;
    private readonly ConfigLoader<HealthMonitorConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly InteractionService _interactions;
    private readonly DiscordLogAdapter _discordLogAdapter;
    private readonly Notifier _notifier;
    private readonly CommandSynchronizer _commandSynchronizer;
    private readonly BotRegistryService _registry;
    private readonly HostMetricsService _hostMetrics;
    private readonly HealthEvaluator _evaluator;
    private readonly HealthIngressServer _ingressServer;
    private readonly DashboardRenderer _dashboardRenderer;
    private bool _isFirstTime = true;

    public HealthMonitorBotService(ILogger logger, ProxyUrl? proxyUrl)
    {
        _logger = logger.ForContext(LogConfigurator.RootContext);
        _logger.Info("初始化 HealthMonitorBotService...");

        _privateServices = ConfigurePrivateServices(proxyUrl, _logger);

        try
        {
            _configLoader = _privateServices.GetRequiredService<ConfigLoader<HealthMonitorConfig>>();
            _token = _configLoader.Value.DeployerConfig.ResolveRequiredBotToken(DefaultBotTokenEnvVar, _logger);

            _discordLogAdapter = _privateServices.GetRequiredService<DiscordLogAdapter>();
            _client = _privateServices.GetRequiredService<DiscordSocketClient>();
            _interactions = _privateServices.GetRequiredService<InteractionService>();
            _notifier = _privateServices.GetRequiredService<Notifier>();
            _commandSynchronizer = _privateServices.GetRequiredService<CommandSynchronizer>();
            _registry = _privateServices.GetRequiredService<BotRegistryService>();
            _hostMetrics = _privateServices.GetRequiredService<HostMetricsService>();
            _evaluator = _privateServices.GetRequiredService<HealthEvaluator>();
            _ingressServer = _privateServices.GetRequiredService<HealthIngressServer>();
            _dashboardRenderer = _privateServices.GetRequiredService<DashboardRenderer>();
        }
        catch
        {
            (_privateServices as IDisposable)?.Dispose();
            throw;
        }

        _logger.Info("✅ HealthMonitorBotService 初始化完成。");
    }

    internal static IServiceCollection RegisterMonitorCoreServices(
        IServiceCollection services,
        ILogger logger)
    {
        return services
            .AddSingleton(logger)
            .AddSingleton(provider => provider.GetRequiredService<ConfigLoader<HealthMonitorConfig>>().Value.MonitorOptions)
            .AddSingleton(provider => RateLimitedExecutor.CreateSmoothPerRequest(
                concurrency: 10,
                qps: 20,
                channelSize: 1024,
                onError: ex => provider.GetRequiredService<ILogger>().Error(ex, "HealthMonitor REST 限速器异常")))
            .AddNotificationSender()
            .AddSingleton<DashboardDirtyQueue>()
            .AddSingleton<IDashboardNotifier>(provider => provider.GetRequiredService<DashboardDirtyQueue>())
            .AddSingleton<AlertNotifier>(provider => new AlertNotifier(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<HealthMonitorConfig>>(),
                provider.GetRequiredService<IDiscordNotificationSender>()))
            .AddSingleton<IAlertSink>(provider => provider.GetRequiredService<AlertNotifier>())
            .AddSingleton<IDashboardDiscordGateway, DiscordDashboardGateway>()
            .AddSingleton<IProcessLivenessChecker, LinuxProcessLivenessChecker>()
            .AddSingleton<ICommandRunner, ProcessCommandRunner>()
            .AddSingleton<SystemdProbe>(provider => new SystemdProbe(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ICommandRunner>(),
                provider.GetRequiredService<IProcessLivenessChecker>()))
            .AddSingleton<IBotOfflineDiagnosticProbe>(provider => provider.GetRequiredService<SystemdProbe>())
            .AddSingleton<IHostMetricsSampler, LinuxHostMetricsSampler>()
            .AddSingleton<HostMetricsService>(provider => new HostMetricsService(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<IHostMetricsSampler>(),
                provider.GetRequiredService<IDashboardNotifier>(),
                provider.GetRequiredService<MonitorOptions>()))
            .AddSingleton<BotRegistryService>()
            .AddSingleton<HealthEvaluator>()
            .AddSingleton<DashboardRenderer>(provider => new DashboardRenderer(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<ConfigLoader<HealthMonitorConfig>>(),
                provider.GetRequiredService<BotRegistryService>(),
                provider.GetRequiredService<HostMetricsService>(),
                provider.GetRequiredService<DashboardDirtyQueue>(),
                provider.GetRequiredService<IDashboardDiscordGateway>()))
            .AddSingleton<HealthIngressServer>();
    }

    private IServiceProvider ConfigurePrivateServices(ProxyUrl? proxyUrl, ILogger logger)
    {
        _logger.Info("配置私有服务容器...");

        var services = new ServiceCollection()
            // ==== 框架 ====
            .AddSingleton<ConfigLoader<HealthMonitorConfig>>()
            .AddDiscordSocketClient(proxyUrl)
            .AddInteractionService()
            .AddDiscordLogAdapter()
            .AddStatusNotifier()
            .AddCommandSynchronizer()
            .AddSessionManager()
            // ==== 持久化 ====
            .AddSingleton(provider => new DocumentStore<MonitorRegistryDocument>(
                documentName: "MonitorRegistry",
                typeInfo: HealthMonitorJson.Context.MonitorRegistryDocument,
                logError: ex => provider.GetRequiredService<ILogger>().Error(ex, "监控注册表持久化失败"),
                allowCorruptRebuild: true));

        return RegisterMonitorCoreServices(services, logger).BuildServiceProvider();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.Info("启动 HealthMonitorBotService...");

        _client.Log += _discordLogAdapter.Handle;
        _client.Ready += ReadyAsync;
        _client.InteractionCreated += HandleInteractionAsync;
        _client.MessageReceived += HandleMessageCommandAsync;

        await _interactions.AddModulesAsync(Assembly.GetExecutingAssembly(), _privateServices);
        _logger.Info("斜杠命令模块已加载。");

        await _client.LoginAsync(TokenType.Bot, _token);
        await _client.StartAsync();

        _logger.Info("HealthMonitorBotService 已启动，等待连接完成...");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Info("正在停止 HealthMonitorBotService...");

        _client.Log -= _discordLogAdapter.Handle;
        _client.Ready -= ReadyAsync;
        _client.InteractionCreated -= HandleInteractionAsync;
        _client.MessageReceived -= HandleMessageCommandAsync;

        await _dashboardRenderer.StopAsync();
        await _hostMetrics.StopAsync();
        await _evaluator.StopAsync();
        await _ingressServer.StopAsync(CancellationToken.None);
        await _registry.FlushAsync();

        await _client.StopAsync();

        if (_privateServices is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }

        _logger.Info("✅ HealthMonitorBotService 已停止。");
    }

    private async Task ReadyAsync()
    {
        try
        {
            _logger.Info(
                "🎉 Bot 已就绪: {User}#{Discriminator}",
                _client.CurrentUser.Username,
                _client.CurrentUser.Discriminator);

            if (_isFirstTime)
            {
                _isFirstTime = false;

                try
                {
                    _ingressServer.Start();
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "启动健康上报 HTTP 服务端失败");
                }

                _hostMetrics.Start();
                _evaluator.Start();
                _dashboardRenderer.Start();

                var guildIds = _configLoader.Value.GuildConfigs.Keys.ToList();
                await _commandSynchronizer.SyncCommandsToDeployGuildsAsync(guildIds);
                await _notifier.SendLoginNotificationAsync(
                    _configLoader.Value.DeployerConfig.LogChannelId,
                    guildIds);
            }
            else
            {
                await _notifier.ReConnect(_configLoader.Value.DeployerConfig.PrimaryMaintainerId);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "ReadyAsync 出现异常");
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
