using System.Reflection;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.AI;
using Lunarium.Bot.AI.Interaction;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Moderation.AppInteraction;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Jobs;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Bot.Moderation.Workflow;
using Lunarium.Common.Net;
using Lunarium.Common.Storage;
using Lunarium.Logging;
using Lunarium.Logging.Extensions;
using Lunarium.Scheduler;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lunarium.Bot.Moderation;

/// <summary>
/// <c>Lunarium.Bot.Moderation</c> 宿主服务。
/// <para>
/// 独立开启 <see cref="GatewayIntents.MessageContent"/> 特权意图监控白名单论坛频道；
/// 处罚执行通过本机 HTTP RPC 与 <c>Lunarium.Bot.Archive</c> 协同，AI 预审通过 <see cref="IAiAgentRunner"/> 驱动。
/// </para>
/// </summary>
public sealed class ModerationBotService : IHostedService
{
    private const string DefaultBotTokenEnvVar = "MODERATION_BOT_TOKEN";

    private readonly string _token;
    private readonly ILogger _logger;
    private readonly IServiceProvider _privateServices;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly InteractionService _interactions;
    private readonly DiscordLogAdapter _discordLogAdapter;
    private readonly HealthMonitor _healthMonitoring;
    private readonly Notifier _notifier;
    private readonly CommandSynchronizer _commandSynchronizer;
    private readonly ModerationWorkflowService _workflow;
    private readonly LunariumScheduler _scheduler;
    private readonly IAiAgentRunner _agentRunner;
    private readonly AiKeyEntryNotifier _aiKeyEntryNotifier;
    private bool _isFirstTime = true;

    public ModerationBotService(ILogger logger, ProxyUrl? proxyUrl)
    {
        _logger = logger.ForContext(LogConfigurator.RootContext);
        _logger.Info("初始化 ModerationBotService...");

        _privateServices = ConfigurePrivateServices(_logger, proxyUrl);
        try
        {
            _configLoader = _privateServices.GetRequiredService<ConfigLoader<ModerationConfig>>();
            _token = _configLoader.Value.DeployerConfig.ResolveRequiredBotToken(DefaultBotTokenEnvVar, _logger);

            _discordLogAdapter = _privateServices.GetRequiredService<DiscordLogAdapter>();
            _client = _privateServices.GetRequiredService<DiscordSocketClient>();
            _interactions = _privateServices.GetRequiredService<InteractionService>();
            _healthMonitoring = _privateServices.GetRequiredService<HealthMonitor>();
            _notifier = _privateServices.GetRequiredService<Notifier>();
            _commandSynchronizer = _privateServices.GetRequiredService<CommandSynchronizer>();
            _workflow = _privateServices.GetRequiredService<ModerationWorkflowService>();
            _scheduler = _privateServices.GetRequiredService<LunariumScheduler>();
            _agentRunner = _privateServices.GetRequiredService<IAiAgentRunner>();
            _aiKeyEntryNotifier = _privateServices.GetRequiredService<AiKeyEntryNotifier>();
        }
        catch
        {
            (_privateServices as IDisposable)?.Dispose();
            throw;
        }

        _logger.Info("✅ ModerationBotService 初始化完成。");
    }

    private IServiceProvider ConfigurePrivateServices(ILogger logger, ProxyUrl? proxyUrl)
    {
        _logger.Info("配置 ModerationBotService 私有服务容器...");

        return new ServiceCollection()
            // ==== 核心基础设施 ====
            .AddSingleton(logger)
            .AddSingleton<ConfigLoader<ModerationConfig>>()
            .AddDiscordSocketClient(proxyUrl, config =>
            {
                // 需要读取论坛帖内普通消息正文，因此显式开启 MessageContent 特权意图。
                config.GatewayIntents = GatewayIntents.AllUnprivileged | GatewayIntents.MessageContent;
                config.MessageCacheSize = 256;
            })
            .AddInteractionService()
            .AddDiscordLogAdapter()
            .AddStatusNotifier()
            .AddCommandSynchronizer()
            .AddHealthMonitor<ModerationConfig>()
            .AddSessionManager()
            .AddLunariumAi(proxyUrl, sp => sp.GetRequiredService<ConfigLoader<ModerationConfig>>().Value.AiConfig)
            .AddLunariumAiInteraction<ModerationConfig>()
            // ==== 限流与持久化 ====
            .AddSingleton(provider => RateLimitedExecutor.CreateSmoothPerRequest(
                concurrency: 10,
                qps: 30,
                channelSize: 2048,
                onError: ex => provider.GetRequiredService<ILogger>().Error(ex, "Moderation 限速器异常")))
            .AddSingleton(provider => new DocumentStore<MessageWindowDocument>(
                documentName: "ModerationMessageWindow",
                typeInfo: ModerationJsonContext.Relaxed.MessageWindowDocument,
                logError: ex => provider.GetRequiredService<ILogger>().Error(ex, "论坛消息滑窗缓存持久化失败"),
                allowCorruptRebuild: true))
            .AddSingleton(provider => new DocumentStore<ViolationLedgerDocument>(
                documentName: "ModerationViolationLedger",
                typeInfo: ModerationJsonContext.Relaxed.ViolationLedgerDocument,
                logError: ex => provider.GetRequiredService<ILogger>().Error(ex, "违规账本持久化失败"),
                allowCorruptRebuild: true))
            .AddSingleton(provider => new DocumentStore<ScriptPenaltyDocument>(
                documentName: "ModerationScriptPenalties",
                typeInfo: ModerationJsonContext.Relaxed.ScriptPenaltyDocument,
                logError: ex => provider.GetRequiredService<ILogger>().Error(ex, "脚本处罚档案持久化失败"),
                allowCorruptRebuild: true))
            // ==== 检测、预审、执行与工作流 ====
            .AddSingleton<ForumMessageCache>()
            .AddSingleton<RuleDetectionEngine>()
            .AddSingleton<IMessageDeleteAuditor, DiscordAuditLogDeleteAuditor>()
            .AddSingleton<MessageDeleteTracker>()
            .AddSingleton<ViolationLedgerService>()
            .AddSingleton<ScriptPenaltyService>()
            .AddSingleton<ModerationCaseLocalData>()
            .AddSingleton<ModerationCaseStore>()
            .AddSingleton<IArchiveRpcClient, LocalArchiveRpcClient>()
            .AddSingleton<DiscordEnforcementGateway>()
            .AddSingleton<IDiscordEnforcementGateway>(sp => sp.GetRequiredService<DiscordEnforcementGateway>())
            .AddSingleton<ModerationTriageService>()
            .AddSingleton<EnforcementExecutor>()
            .AddSingleton<ModerationWorkflowService>()
            // ==== 定时调度任务（Lunarium.Scheduler） ====
            .AddSingleton<CacheMaintenanceJob>()
            .AddSingleton<ModerationCaseArchiveJob>()
            .AddSingleton<LunariumScheduler>(provider =>
                new LunariumScheduler(provider, logger.ToMicrosoftLogger("Scheduler")))
            .BuildServiceProvider();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.Info("启动 ModerationBotService...");

        LogAiTriageStatusOnStartup();

        _client.Log += _discordLogAdapter.Handle;
        _client.Ready += ReadyAsync;
        _client.InteractionCreated += HandleInteractionAsync;
        _client.MessageReceived += HandleMessageReceivedAsync;
        _client.MessageDeleted += _workflow.HandleMessageDeletedAsync;

        await _interactions.AddModulesAsync(Assembly.GetEntryAssembly(), _privateServices);
        await _interactions.AddLunariumAiInteractionModulesAsync(_privateServices);
        _logger.Info("斜杠命令与交互模块已加载。");

        await _client.LoginAsync(TokenType.Bot, _token);
        await _client.StartAsync();

        _logger.Info("ModerationBotService 已启动，等待连接完成...");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Info("正在停止 ModerationBotService...");

        // 1. 先停调度器并断开 Gateway 事件，避免停机期间继续调度任务或写入缓存/入队
        _scheduler.Stop();
        _client.Log -= _discordLogAdapter.Handle;
        _client.Ready -= ReadyAsync;
        _client.InteractionCreated -= HandleInteractionAsync;
        _client.MessageReceived -= HandleMessageReceivedAsync;
        _client.MessageDeleted -= _workflow.HandleMessageDeletedAsync;
        _healthMonitoring.RemoveConnectEventHandler();

        await _scheduler.DisposeAsync();

        // 2. 排空 AI 预审队列并刷新持久化缓存
        await _workflow.StopAsync();

        // 3. 停止 Discord 客户端
        await _client.StopAsync();

        // 4. 释放私有容器（自动触发所有 Store/Service 的 DisposeAsync）
        if (_privateServices is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }

        _logger.Info("✅ ModerationBotService 已停止。");
    }

    private async Task ReadyAsync()
    {
        try
        {
            _logger.Info("🎉 Bot 已就绪: {User}#{Discriminator}",
                _client.CurrentUser.Username, _client.CurrentUser.Discriminator);

            if (_isFirstTime)
            {
                _healthMonitoring.AddConnectEventHandler();
                _workflow.Start();

                var timeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
                _scheduler
                    .ScheduleIntervalAsync<CacheMaintenanceJob>(intervalMinutes: 10, name: "消息缓存维护", timeZone: timeZone)
                    .ScheduleIntervalAsync<ModerationCaseArchiveJob>(intervalMinutes: 30, name: "历史单据归档", timeZone: timeZone);
                _scheduler.Start();
                _logger.Info("定时任务调度器已启动:\n{Jobs}", _scheduler.GetAllJobsInfo());

                _isFirstTime = false;

                var guildIds = _configLoader.Value.GuildConfigs.Keys.ToList();

                await _commandSynchronizer.SyncCommandsToDeployGuildsAsync(guildIds);

                await _notifier.SendLoginNotificationAsync(
                    _configLoader.Value.DeployerConfig.LogChannelId,
                    guildIds);

                // 启用 AI 预审但未配置 Key 时，在运维日志频道留一个仅部署者/维护者可用的输入入口
                await _aiKeyEntryNotifier.NotifyIfKeyMissingAsync(
                    """
                    论坛风控 AI 预审需要 DeepSeek API Key。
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
            _logger.Error(ex, "ReadyAsync 出现异常");
        }
    }

    private void LogAiTriageStatusOnStartup()
    {
        var aiConfig = _configLoader.Value.AiConfig;
        if (!aiConfig.Enabled)
        {
            _logger.Info("AI 预审: 已在配置中关闭（AiConfig.Enabled = false）");
        }
        else if (_agentRunner.IsAvailable)
        {
            _logger.Info("AI 预审: 已启用（Model={Model}, ReasoningEffort={Effort}）",
                aiConfig.DefaultModel, aiConfig.ReasoningEffort);
        }
        else
        {
            _logger.Warning(
                "AI 预审: 未找到 API Key，将暂降级转人工。请配置 AiConfig.ApiKeyFile、设置环境变量 {EnvVar}，或使用 /llm配置 设置密钥 在运行期设置",
                aiConfig.ApiKeyEnvironmentVariable);
        }
    }

    private async Task HandleMessageReceivedAsync(SocketMessage message)
    {
        // 先处理 @Bot 维护命令同步，再进入论坛风控消息检测（二者互不阻塞）。
        try
        {
            await _commandSynchronizer.HandleMessageAsync(
                message,
                _configLoader.Value.DeployerConfig.GetMaintainerIds(),
                _configLoader.Value.GuildConfigs.Keys.ToList());
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理文本消息命令失败: MessageId={MessageId}", message.Id);
        }

        await _workflow.HandleMessageReceivedAsync(message);
    }

    private async Task HandleInteractionAsync(SocketInteraction interaction)
    {
        try
        {
            var context = new SocketInteractionContext(_client, interaction);
            var result = await _interactions.ExecuteCommandAsync(context, _privateServices);

            if (!result.IsSuccess)
            {
                _logger.Warning("交互执行失败: Type={Type}, Error={Error}, Reason={Reason}",
                    interaction.Type, result.Error, result.ErrorReason ?? "(none)");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理交互时发生错误: InteractionId={InteractionId}", interaction.Id);
        }
    }
}
