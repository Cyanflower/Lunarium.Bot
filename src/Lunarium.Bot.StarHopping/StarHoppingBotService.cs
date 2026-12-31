using System.Reflection;

using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.StarHopping.AppInteraction;
using Lunarium.Bot.StarHopping.Component;
using Lunarium.Bot.StarHopping.Jobs;
using Lunarium.Bot.StarHopping.Model;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Common.Net;
using Lunarium.Common.Storage;
using Lunarium.Common.UID;
using Lunarium.Logging;
using Lunarium.Logging.Extensions;
using Lunarium.Scheduler;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lunarium.Bot.StarHopping;

/// <summary>
/// 星图入口与频道守卫 Bot 宿主服务。
/// </summary>
public sealed class StarHoppingBotService : IHostedService
{
    private const string DefaultBotTokenEnvVar = "STARHOPPING_BOT_TOKEN";

    private readonly string _token;
    private readonly ILogger _logger;
    private readonly ILogger _launchActivityLogger;
    private readonly IServiceProvider _privateServices;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly InteractionService _interactions;
    private readonly DiscordLogAdapter _discordLogAdapter;
    private readonly HealthMonitor _healthMonitoring;
    private readonly Notifier _notifier;
    private readonly CommandSynchronizer _commandSynchronizer;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly LunariumScheduler _scheduler;
    private readonly PanelChannelGuard _panelChannelGuard;
    private readonly BlacklistService _blacklistService;
    private readonly StarLightRoleService _roleService;
    private bool _isFirstTime = true;

    public StarHoppingBotService(ILogger logger, ProxyUrl? proxyUrl)
    {
        _logger = logger.ForContext(LogConfigurator.RootContext);
        _launchActivityLogger = _logger.ForContext("AppInteraction.LaunchActivity");
        _logger.Info("初始化 StarHoppingBotService...");

        _privateServices = ConfigurePrivateServices(_logger, proxyUrl);
        try
        {
            _configLoader = _privateServices.GetRequiredService<ConfigLoader<StarHoppingConfig>>();
            _token = _configLoader.Value.DeployerConfig.ResolveRequiredBotToken(DefaultBotTokenEnvVar, _logger);
            _discordLogAdapter = _privateServices.GetRequiredService<DiscordLogAdapter>();
            _client = _privateServices.GetRequiredService<DiscordSocketClient>();
            _interactions = _privateServices.GetRequiredService<InteractionService>();
            _healthMonitoring = _privateServices.GetRequiredService<HealthMonitor>();
            _notifier = _privateServices.GetRequiredService<Notifier>();
            _commandSynchronizer = _privateServices.GetRequiredService<CommandSynchronizer>();
            _rateLimitedExecutor = _privateServices.GetRequiredService<RateLimitedExecutor>();
            _scheduler = _privateServices.GetRequiredService<LunariumScheduler>();
            _panelChannelGuard = _privateServices.GetRequiredService<PanelChannelGuard>();
            _blacklistService = _privateServices.GetRequiredService<BlacklistService>();
            _roleService = _privateServices.GetRequiredService<StarLightRoleService>();
        }
        catch
        {
            (_privateServices as IDisposable)?.Dispose();
            throw;
        }

        _logger.Info("✅ StarHoppingBotService 初始化完成。");
    }

    private IServiceProvider ConfigurePrivateServices(ILogger logger, ProxyUrl? proxyUrl)
    {
        _logger.Info("配置 StarHoppingBotService 的私有服务容器...");

        var services = new ServiceCollection()
            .AddSingleton<ConfigLoader<StarHoppingConfig>>()
            .AddDiscordSocketClient(proxyUrl, config =>
            {
                // 仅需接收服务器消息事件、交互与 DM 交互；不需要 MessageContent 特权意图。
                config.GatewayIntents = GatewayIntents.Guilds
                    | GatewayIntents.GuildMessages
                    | GatewayIntents.DirectMessages;
            });

        return RegisterStarHoppingCoreServices(services, logger).BuildServiceProvider();
    }

    internal static IServiceCollection RegisterStarHoppingCoreServices(
        IServiceCollection services,
        ILogger logger,
        string? storageDirectory = null)
    {
        return services
            .AddSingleton(logger)
            .AddInteractionService()
            .AddDiscordLogAdapter()
            .AddStatusNotifier()
            .AddSingleton(provider => new CommandSynchronizer(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<InteractionService>(),
                IsGlobalCommandModule))
            .AddHealthMonitor<StarHoppingConfig>()
            .AddSingleton(provider => RateLimitedExecutor.CreateSmoothPerRequest(
                concurrency: 10,
                qps: 30,
                channelSize: 2048,
                onError: ex =>
                {
                    provider.GetRequiredService<ILogger>().Error(ex, "StarHopping 限速器内部异常");
                }))
            .AddSingleton(provider =>
            {
                var monitor = provider.GetRequiredService<BlacklistPersistenceMonitor>();
                return new DocumentStore<BlacklistDocument>(
                    documentName: "StarHoppingBlacklist",
                    typeInfo: BlacklistJsonContext.Relaxed.BlacklistDocument,
                    logError: monitor.OnStorageError,
                    // 黑名单属于安全控制：损坏文件必须阻止启动并由运维处理，禁止静默重建为空。
                    allowCorruptRebuild: false,
                    storageDirectory: storageDirectory);
            })
            .AddSingleton(provider => new BlacklistPersistenceMonitor(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<HealthMonitor>()))
            .AddSingleton<BlacklistService>()
            .AddSingleton<UserOperationGate>()
            .AddSingleton<StarLightRoleService>()
            .AddSingleton<PanelService>()
            .AddSingleton<PanelChannelGuard>()
            .AddSingleton(provider => new LunariumScheduler(
                provider,
                provider.GetRequiredService<ILogger>().ToMicrosoftLogger("Scheduler")))
            .AddSingleton(provider => new BlacklistCleanupJob(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<BlacklistService>(),
                provider.GetRequiredService<LunariumScheduler>(),
                provider.GetRequiredService<HealthMonitor>()));
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.Info("启动 StarHoppingBotService...");

        _client.Log += _discordLogAdapter.Handle;
        _client.Ready += ReadyAsync;
        _client.InteractionCreated += HandleInteractionAsync;
        _client.MessageReceived += HandleMessageReceivedAsync;

        await _interactions.AddModulesAsync(
            Assembly.GetExecutingAssembly(),
            _privateServices);
        _logger.Info("斜杠命令模块已加载。");

        await _client.LoginAsync(TokenType.Bot, _token);
        await _client.StartAsync();

        _logger.Info("StarHoppingBotService 已启动，等待连接完成...");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Info("正在停止 StarHoppingBotService...");

        await _healthMonitoring.StopReportingAsync("GracefulShutdown", CancellationToken.None);

        _scheduler.Stop();

        _client.Log -= _discordLogAdapter.Handle;
        _client.Ready -= ReadyAsync;
        _client.InteractionCreated -= HandleInteractionAsync;
        _client.MessageReceived -= HandleMessageReceivedAsync;

        _healthMonitoring.RemoveConnectEventHandler();

        await _scheduler.DisposeAsync();
        await _client.StopAsync();
        await _rateLimitedExecutor.DisposeAsync();

        if (_privateServices is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }

        _logger.Info("✅ StarHoppingBotService 已停止。");
    }

    private async Task ReadyAsync()
    {
        var wasFirstTime = _isFirstTime;
        try
        {
            _logger.Info("🎉 Bot 已就绪: {User}#{Discriminator}",
                _client.CurrentUser.Username, _client.CurrentUser.Discriminator);

            if (_isFirstTime)
            {
                var timeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
                _scheduler.ScheduleIntervalAsync<BlacklistCleanupJob>(
                    intervalMinutes: 5,
                    name: BlacklistCleanupJob.JobName,
                    timeZone: timeZone);
                _scheduler.Start();
                _logger.Info("定时任务调度器已启动:\n{Jobs}", _scheduler.GetAllJobsInfo());

                // 等待调度器计算初始 NextRun，确保首次健康注册携带完整的 InitialJobs
                var waitDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
                while (DateTimeOffset.UtcNow < waitDeadline)
                {
                    var jobs = _scheduler.GetJobs();
                    if (jobs.Count > 0 && jobs.All(job => job.NextRun is not null))
                    {
                        break;
                    }

                    await Task.Delay(20);
                }

                _healthMonitoring.RegisterScheduledJobs(_scheduler, TimeSpan.FromMinutes(15));
                _healthMonitoring.AddConnectEventHandler();
                _isFirstTime = false;

                var guildIds = _configLoader.Value.GuildConfigs.Keys.ToList();
                await _commandSynchronizer.SyncCommandsToDeployGuildsAsync(guildIds);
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

            await _panelChannelGuard.SweepConfiguredChannelsAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "ReadyAsync 出现异常: FirstTime={FirstTime}", wasFirstTime);
        }
    }

    private async Task HandleMessageReceivedAsync(SocketMessage message)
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
            _logger.Error(ex, "处理文本消息命令失败: MessageId={MessageId}", message.Id);
        }

        await _panelChannelGuard.HandleMessageAsync(message);
    }

    private async Task HandleInteractionAsync(SocketInteraction interaction)
    {
        if (interaction is SocketMessageComponent component && IsLaunchActivityCustomId(component.Data.CustomId))
        {
            await HandleLaunchActivityAsync(component);
            return;
        }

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

    private static bool IsGlobalCommandModule(ModuleInfo module)
        => module.ContextTypes?.Contains(InteractionContextType.BotDm) == true;

    private static bool IsLaunchActivityCustomId(string customId)
        => customId is EntryPanelComponent.LaunchInChannelCustomId or EntryPanelComponent.DmLaunchCustomId;

    private async Task HandleLaunchActivityAsync(SocketMessageComponent component)
    {
        using var track = _launchActivityLogger.BeginTrack(NanoId.GenerateUtf8(10));
        var customId = component.Data.CustomId;
        var channelId = component.ChannelId ?? component.Channel?.Id;

        try
        {
            if (customId == EntryPanelComponent.DmLaunchCustomId)
            {
                if (component.GuildId is not null || component.Channel is not IDMChannel)
                {
                    track.Warning("私信拉起 Activity 被拒绝: 非私信上下文, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                        component.GuildId, channelId, component.User.Id);
                    await component.RespondAsync(
                        components: MessagePrefab.AuthFail("该按钮只能在私信入口面板中使用"),
                        allowedMentions: AllowedMentions.None,
                        ephemeral: true);
                    return;
                }

                var dmBlacklist = _blacklistService.GetActive(component.User.Id, DateTimeOffset.UtcNow);
                if (dmBlacklist is not null)
                {
                    track.Warning("私信拉起 Activity 被黑名单拦截: UserId={UserId}, ExpiresAt={ExpiresAt}",
                        component.User.Id, dmBlacklist.ExpiresAtUtc);
                    await component.RespondAsync(
                        components: MessagePrefab.AnyFail(
                            BlacklistMessageFormatter.Format(dmBlacklist, "进入星图"),
                            "### 无法进入星图"),
                        allowedMentions: AllowedMentions.None,
                        ephemeral: true);
                    return;
                }

                var memberGuildIds = await _roleService.GetMemberGuildIdsAsync(component.User.Id, CancellationToken.None);
                if (memberGuildIds.Count == 0)
                {
                    track.Warning("私信拉起 Activity 被拒绝: 用户不是已配置服务器成员, UserId={UserId}",
                        component.User.Id);
                    await component.RespondAsync(
                        components: MessagePrefab.AuthFail("你不是已配置服务器的成员，无法进入星图"),
                        allowedMentions: AllowedMentions.None,
                        ephemeral: true);
                    return;
                }

                await component.LaunchActivityAsync();
                track.Info(
                    "已拉起星图 Activity: CustomId={CustomId}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                    customId, component.GuildId, channelId, component.User.Id);
                return;
            }

            if (component.GuildId is not { } guildId || channelId is not { } resolvedChannelId)
            {
                track.Warning("拉起 Activity 被拒绝: 非服务器入口面板交互, CustomId={CustomId}, UserId={UserId}",
                    customId, component.User.Id);
                await component.RespondAsync(
                    components: MessagePrefab.AuthFail("该按钮只能在服务器入口面板中使用"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            if (!_configLoader.Value.GuildConfigs.TryGetValue(guildId, out var config))
            {
                track.Warning("拉起 Activity 被拒绝: 当前配置中并无本服务器配置, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                    guildId, resolvedChannelId, component.User.Id);
                await component.RespondAsync(
                    components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            if (config.EntryPanelChannel != resolvedChannelId
                || config.EntryPanelMessageId == 0
                || component.Message?.Id != config.EntryPanelMessageId)
            {
                track.Warning("拉起 Activity 被拒绝: 面板消息已失效, GuildId={GuildId}, ChannelId={ChannelId}, MessageId={MessageId}, ConfiguredChannelId={ConfiguredChannelId}, ConfiguredMessageId={ConfiguredMessageId}, UserId={UserId}",
                    guildId, resolvedChannelId, component.Message?.Id, config.EntryPanelChannel, config.EntryPanelMessageId, component.User.Id);
                await component.RespondAsync(
                    components: MessagePrefab.AuthFail("该入口面板已失效，请使用当前入口面板"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            var blacklist = _blacklistService.GetActive(component.User.Id, DateTimeOffset.UtcNow);
            if (blacklist is not null)
            {
                track.Warning("拉起 Activity 被黑名单拦截: GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}, ExpiresAt={ExpiresAt}",
                    guildId, resolvedChannelId, component.User.Id, blacklist.ExpiresAtUtc);
                await component.RespondAsync(
                    components: MessagePrefab.AnyFail(
                        BlacklistMessageFormatter.Format(blacklist, "进入星图"),
                        "### 无法进入星图"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            await component.LaunchActivityAsync();
            track.Info(
                "已拉起星图 Activity: CustomId={CustomId}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                customId, guildId, resolvedChannelId, component.User.Id);
        }
        catch (Exception ex)
        {
            track.Error(ex,
                "拉起星图 Activity 失败: CustomId={CustomId}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                customId, component.GuildId, component.ChannelId, component.User.Id);

            try
            {
                if (!component.HasResponded)
                {
                    await component.RespondAsync(
                        components: MessagePrefab.FunctionFail("拉起星图失败，请稍后重试或从应用入口进入。"),
                        allowedMentions: AllowedMentions.None,
                        ephemeral: true);
                }
            }
            catch (Exception fallbackEx)
            {
                track.Warning(fallbackEx, "发送拉起 Activity 失败提示时出错: InteractionId={InteractionId}", component.Id);
            }
        }
    }
}
