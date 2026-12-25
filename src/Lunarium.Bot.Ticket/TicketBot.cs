using Lunarium.Common.Net;
using Lunarium.Logging;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Proto.Health;
using Lunarium.Bot.Ticket.Health;
using Lunarium.Bot.Ticket.Model;
using Lunarium.Bot.Ticket.TicketService;
using Lunarium.Bot.Ticket.AppInteraction;
using Lunarium.Bot.AI;
using Lunarium.Bot.AI.Interaction;

using System.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Discord;
using Discord.Interactions;
using Discord.Net.Rest;
using Discord.Net.WebSockets;
using Discord.WebSocket;

namespace Lunarium.Bot.Ticket;

public class TicketBotService : IHostedService
{
    private const string DefaultBotTokenEnvVar = "TICKET_BOT_TOKEN";

    private readonly string _token;
    private readonly ILogger _logger;
    private readonly IServiceProvider _privateServices;
    private readonly ConfigLoader<TicketConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly InteractionService _interactions;
    private readonly DiscordLogAdapter _discordLogAdapter;
    private readonly HealthMonitor _healthMonitoring;
    private readonly ITicketHealthReporter _healthReporter;
    private readonly Notifier _notifier;
    private readonly CommandSynchronizer _commandSynchronizer;
    private readonly TicketManager _ticketManager;
    private readonly TicketMaintenanceService _maintenance;
    private readonly IAiClient _aiClient;
    private readonly AiKeyEntryNotifier _aiKeyEntryNotifier;
    private bool _isFirstTime = true;

    public TicketBotService(ILogger logger, ProxyUrl? proxyUrl)
    {
        _logger = logger.ForContext(LogConfigurator.RootContext);
        _logger.Info("初始化 TicketBotService...");
        // 构建私有DI容器
        _privateServices = ConfigurePrivateServices(proxyUrl, _logger);
        try
        {
            // 从私有DI容器中取出服务
            _configLoader = _privateServices.GetRequiredService<ConfigLoader<TicketConfig>>();
            _token = _configLoader.Value.DeployerConfig.ResolveRequiredBotToken(DefaultBotTokenEnvVar, _logger);

            _discordLogAdapter = _privateServices.GetRequiredService<DiscordLogAdapter>();
            _client = _privateServices.GetRequiredService<DiscordSocketClient>();
            _interactions = _privateServices.GetRequiredService<InteractionService>();
            _healthMonitoring = _privateServices.GetRequiredService<HealthMonitor>();
            _healthReporter = _privateServices.GetRequiredService<ITicketHealthReporter>();
            _notifier = _privateServices.GetRequiredService<Notifier>();
            _commandSynchronizer = _privateServices.GetRequiredService<CommandSynchronizer>();
            _ticketManager = _privateServices.GetRequiredService<TicketManager>();
            _maintenance = _privateServices.GetRequiredService<TicketMaintenanceService>();
            _aiClient = _privateServices.GetRequiredService<IAiClient>();
            _aiKeyEntryNotifier = _privateServices.GetRequiredService<AiKeyEntryNotifier>();
        }
        catch
        {
            (_privateServices as IDisposable)?.Dispose();
            throw;
        }
    }

    private IServiceProvider ConfigurePrivateServices(ProxyUrl? proxyUrl, ILogger logger)
    {
        _logger.Info("配置 TicketBotService 的私有服务容器...");

        var services = new ServiceCollection()
            // ==== 核心部分 ====
            // 注册 Discord 客户端，并按需配置代理
            // MessageContent 是特权意图（需在开发者后台开启），工单归档/对话抓取必须读取正文
            .AddDiscordSocketClient(proxyUrl, config =>
            {
                config.GatewayIntents = GatewayIntents.AllUnprivileged | GatewayIntents.MessageContent;
            })
            .AddSingleton<ConfigLoader<TicketConfig>>();

        return RegisterTicketCoreServices(services, logger, proxyUrl).BuildServiceProvider();
    }

    internal static IServiceCollection RegisterTicketCoreServices(
        IServiceCollection services,
        ILogger logger,
        ProxyUrl? proxyUrl = null,
        string? storageDirectory = null)
    {
        return services
            // 注册日志
            .AddSingleton(logger)
            // 注册交互服务
            .AddInteractionService()
            // 注册可选支持服务
            .AddDiscordLogAdapter()
            .AddStatusNotifier()
            .AddCommandSynchronizer()
            .AddHealthMonitor<TicketConfig>()
            .AddSingleton<ITicketHealthReporter>(sp =>
                new TicketHealthReporter(sp.GetRequiredService<HealthMonitor>()))
            .AddSessionManager()
            // ==== 业务部分 ====
            // 工单本地存储（纯 IO）与业务编排（发号 / 索引 / 落盘）
            .AddSingleton(sp =>
                storageDirectory is null
                    ? new TicketLocalData(
                        sp.GetRequiredService<ILogger>(),
                        sp.GetRequiredService<ITicketHealthReporter>())
                    : new TicketLocalData(
                        sp.GetRequiredService<ILogger>(),
                        storageDirectory,
                        sp.GetRequiredService<ITicketHealthReporter>()))
            .AddSingleton(sp => new TicketCooldownStore(
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<TicketLocalData>(),
                sp.GetRequiredService<ITicketHealthReporter>()))
            .AddSingleton(sp => new TicketManager(
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<TicketLocalData>(),
                sp.GetRequiredService<TicketCooldownStore>(),
                sp.GetRequiredService<ITicketHealthReporter>(),
                storageDirectory))
            // 工单卡片投递与 LLM 审核建议
            .AddSingleton(sp => new TicketSuggestionService(
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<ConfigLoader<TicketConfig>>(),
                sp.GetRequiredService<IAiClient>(),
                sp.GetRequiredService<ITicketHealthReporter>()))
            .AddSingleton(sp => new TicketCardService(
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<TicketManager>(),
                sp.GetRequiredService<TicketSuggestionService>(),
                sp.GetRequiredService<ITicketHealthReporter>()))
            // 归档：资源下载 / 对话抓取 / HTML+ZIP 打包
            .AddSingleton<TicketResourceDownloader>()
            .AddSingleton<TicketCrawler>()
            .AddSingleton<TicketArchiveService>()
            // 归档频道删除队列（跨重启）
            .AddSingleton(sp => new TicketDeletionQueue(
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<TicketLocalData>(),
                sp.GetRequiredService<ITicketHealthReporter>()))
            // 审核通过 / 拒绝的生命周期编排
            .AddSingleton(sp => new TicketWorkflowService(
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<TicketManager>(),
                sp.GetRequiredService<TicketCrawler>(),
                sp.GetRequiredService<TicketArchiveService>(),
                sp.GetRequiredService<TicketDeletionQueue>(),
                sp.GetRequiredService<ITicketHealthReporter>()))
            // 自动通过后的“无人回复”安抚（固定文案，定时驱动）
            .AddSingleton<TicketSootheService>()
            // 启动对账 + 自动通过 + 自动安抚后台任务
            .AddSingleton(sp => new TicketMaintenanceService(
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<DiscordSocketClient>(),
                sp.GetRequiredService<ConfigLoader<TicketConfig>>(),
                sp.GetRequiredService<TicketManager>(),
                sp.GetRequiredService<TicketWorkflowService>(),
                sp.GetRequiredService<TicketCardService>(),
                sp.GetRequiredService<TicketDeletionQueue>(),
                sp.GetRequiredService<TicketSootheService>(),
                sp.GetRequiredService<ITicketHealthReporter>()))
            .AddLunariumAi(proxyUrl, sp => sp.GetRequiredService<ConfigLoader<TicketConfig>>().Value.AiConfig)
            .AddLunariumAiInteraction<TicketConfig>();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.Info("启动 TicketBotService...");

        // 先加载本地工单（发号器对账 / 内存索引重建），再登录接交互
        await _ticketManager.InitializeAsync();

        // 明确打印 LLM 状态，避免"审核卡片没有 AI 建议"无从排查
        var aiConfig = _configLoader.Value.AiConfig;
        if (!aiConfig.Enabled)
        {
            _logger.Info("LLM 审核建议: 已在配置中关闭（AiConfig.Enabled = false）");
        }
        else if (_aiClient.IsAvailable)
        {
            _logger.Info("LLM 审核建议: 已启用（Model={Model}, ReasoningEffort={Effort}）",
                aiConfig.DefaultModel, aiConfig.ReasoningEffort);
        }
        else
        {
            _logger.Warning(
                "LLM 审核建议: 未启用（未找到 API Key）。请配置 AiConfig.ApiKeyFile、设置环境变量 {EnvVar}，或使用 /llm配置 设置密钥 在运行期设置",
                aiConfig.ApiKeyEnvironmentVariable);
        }

        // 注册事件处理器
        _client.Log += _discordLogAdapter.Handle;
        _client.Ready += ReadyAsync;
        _client.InteractionCreated += HandleInteractionAsync;
        // 消息命令
        _client.MessageReceived += HandleMessageCommandAsync;

        // 加载命令模块，使用私有DI容器
        await _interactions.AddModulesAsync(Assembly.GetEntryAssembly(), _privateServices);
        await _interactions.AddLunariumAiInteractionModulesAsync(_privateServices);

        _logger.Info("斜杠命令模块已加载。");

        // 登录和启动
        await _client.LoginAsync(TokenType.Bot, _token);
        await _client.StartAsync();

        _logger.Info("TicketBotService 已启动，等待连接完成...");

    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Info("正在停止 TicketBot 服务...");

        // 取消所有事件订阅
        _client.Log -= _discordLogAdapter.Handle;
        _client.Ready -= ReadyAsync;
        _client.InteractionCreated -= HandleInteractionAsync;
        _client.MessageReceived -= HandleMessageCommandAsync;

        _healthMonitoring.RemoveConnectEventHandler();
        await _healthMonitoring.StopReportingAsync("GracefulShutdown", CancellationToken.None);

        await _maintenance.StopAsync(CancellationToken.None);

        await _client.StopAsync();

        // 释放私有服务容器
        if (_privateServices is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }

        _logger.Info("✅ TicketBotService 服务已停止。");
    }

    private async Task ReadyAsync()
    {
        var wasFirstTime = _isFirstTime;
        try
        {
            _logger.Info("🎉 Bot 已就绪！已连接为: {_client.CurrentUser.Username}#{_client.CurrentUser.Discriminator}", _client.CurrentUser.Username, _client.CurrentUser.Discriminator);
            if (_isFirstTime == true)
            {
                // 注册周期维护任务声明后再启动健康上报
                _maintenance.RegisterHealthJobs();
                // 注册连接事件处理器(否则连接状态队列恒为空)
                _healthMonitoring.AddConnectEventHandler();
                _isFirstTime = false;

                // 首次登录：把已加载的斜杠命令同步到各部署服务器
                var guildIds = _configLoader.Value.GuildConfigs.Keys.ToList();
                await _commandSynchronizer.SyncCommandsToDeployGuildsAsync(guildIds);

                // 启动对账 + 自动通过后台任务（首次就绪后才启动，确保 guild 缓存已填充）
                await _maintenance.StartAsync(CancellationToken.None);

                // 登录消息
                await _notifier.SendLoginNotificationAsync(
                    _configLoader.Value.DeployerConfig.LogChannelId,
                    guildIds);

                // 未配置 AI Key 时，在运维日志频道留一个仅部署者/维护者可用的输入入口
                await _aiKeyEntryNotifier.NotifyIfKeyMissingAsync(
                    """
                    LLM 审核建议需要 DeepSeek API Key。
                    仅部署者/维护者可点击下方按钮输入；密钥只保存在进程内存中，重启后会自动回落到密钥文件或环境变量。
                    """);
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
            _healthReporter.ReportIncident(
                "Lifecycle",
                wasFirstTime ? IncidentSeverity.Critical : IncidentSeverity.Error,
                wasFirstTime ? "TicketBot 首次就绪初始化失败" : "TicketBot 重连就绪处理失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "ready-init-fail");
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
