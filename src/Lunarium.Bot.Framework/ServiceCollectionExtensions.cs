using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Notifications;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Common.Net;
using Lunarium.Logging;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net;
using System.ComponentModel.DataAnnotations;
using Discord;
using Discord.Interactions;
using Discord.Net.Rest;
using Discord.Net.WebSockets;
using Discord.WebSocket;
using Lunarium.Common;

namespace Lunarium.Bot.Framework;

/// <summary>
/// Bot 的 DI 注册扩展。
/// <para>
/// 每个方法只做一件事，调用方按需挑选——"核心"只有 Socket 客户端与交互服务，
/// 通知 / 命令同步 / 健康监控都是可选支持能力。
/// </para>
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>注册 <see cref="DiscordSocketClient"/>（可选代理）。</summary>
    public static IServiceCollection AddDiscordSocketClient(
        this IServiceCollection services,
        ProxyUrl? proxyUrl = null,
        Action<DiscordSocketConfig>? configure = null)
    {
        return services.AddSingleton(provider =>
        {
            var config = new DiscordSocketConfig();
            if (proxyUrl is not null)
            {
                var webProxy = proxyUrl.ToWebProxy();
                config.RestClientProvider = DefaultRestClientProvider.Create(useProxy: true, webProxy: webProxy);
                config.WebSocketProvider = DefaultWebSocketProvider.Create(webProxy);
            }

            configure?.Invoke(config);
            return new DiscordSocketClient(config);
        });
    }

    /// <summary>注册 <see cref="InteractionService"/>（依赖 <see cref="DiscordSocketClient"/>）。</summary>
    public static IServiceCollection AddInteractionService(this IServiceCollection services)
    {
        services.TryAddSingleton(provider =>
            new InteractionService(provider.GetRequiredService<DiscordSocketClient>()));

        return services;
    }

    /// <summary>注册 Discord.Net 日志到 Lunarium 日志的桥接器。</summary>
    public static IServiceCollection AddDiscordLogAdapter(this IServiceCollection services)
    {
        services.TryAddSingleton<DiscordLogAdapter>();
        return services;
    }

    /// <summary>注册通用 Discord 组件消息投递器（自动复用已注册的 <see cref="RateLimitedExecutor"/>）。</summary>
    public static IServiceCollection AddNotificationSender(this IServiceCollection services)
    {
        services.TryAddSingleton<IDiscordNotificationSender>(provider =>
            new DiscordNotificationSender(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetService<RateLimitedExecutor>()));

        return services;
    }

    /// <summary>注册上线 / 重连 / 网关事件通知器（内部复用 <see cref="IDiscordNotificationSender"/>）。</summary>
    public static IServiceCollection AddStatusNotifier(this IServiceCollection services)
    {
        services.AddNotificationSender();
        services.TryAddSingleton(provider =>
            new Notifier(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<DiscordSocketClient>(),
                provider.GetRequiredService<IDiscordNotificationSender>()));
        return services;
    }

    /// <summary>注册带去重与限流保护的通用运维告警通知器（从 <see cref="IBotConfig"/> 动态读取回退目标）。</summary>
    public static IServiceCollection AddOpsAlertNotifier<TConfig>(this IServiceCollection services)
        where TConfig : class, IBotConfig, IValidatableObject, new()
    {
        services.AddNotificationSender();
        services.TryAddSingleton<IOpsAlertNotifier>(provider =>
        {
            var logger = provider.GetRequiredService<ILogger>();
            var sender = provider.GetRequiredService<IDiscordNotificationSender>();
            var configLoader = provider.GetRequiredService<ConfigLoader<TConfig>>();
            var initialFallback = configLoader.Value.HealthConfig.Fallback;

            return new OpsAlertNotifier(
                logger,
                sender,
                defaultTargetProvider: () =>
                {
                    var current = configLoader.Value;
                    var fallback = current.HealthConfig.Fallback;
                    var channelId = fallback.ChannelId != 0
                        ? fallback.ChannelId
                        : current.DeployerConfig.LogChannelId;

                    return new OpsAlertTarget(
                        ChannelId: channelId,
                        PrimaryMaintainerId: current.DeployerConfig.PrimaryMaintainerId,
                        MentionMaintainerOnCritical: fallback.MentionMaintainerOnCritical,
                        DirectMessageOnCritical: fallback.DirectMessageOnCritical);
                },
                options: new OpsAlertOptions
                {
                    DedupeWindow = TimeSpan.FromMinutes(Math.Max(1, initialFallback.DedupeMinutes)),
                    MaxAlertsPerMinute = Math.Max(1, initialFallback.MaxAlertsPerMinute),
                });
        });

        return services;
    }

    /// <summary>注册 @bot 重新注册斜杠命令的处理器。</summary>
    public static IServiceCollection AddCommandSynchronizer(this IServiceCollection services)
    {
        services.TryAddSingleton(provider => new CommandSynchronizer(
            provider.GetRequiredService<ILogger>(),
            provider.GetRequiredService<DiscordSocketClient>(),
            provider.GetRequiredService<InteractionService>()));
        return services;
    }

    public static IServiceCollection AddSessionManager(this IServiceCollection services)
    {
        return services.AddSessionManager(Alphabet.Base, 1);
    }

    public static IServiceCollection AddSessionManager(this IServiceCollection services, string keyAlphabet = Alphabet.Base, int expiresHours = 1)
    {
        services.TryAddSingleton(provider =>
        {
            var logger = provider.GetRequiredService<ILogger>();
            return new SessionManager(logger, keyAlphabet, expiresHours);
        });
        return services;
    }
    /// <summary>
    /// 注册健康监控。
    /// <para>
    /// 配置从独立的 <c>appsettings.health.json</c> 读取：运维配置与业务配置分文件，
    /// 业务侧的命令写回不会覆盖运维侧的修改。文件缺失或配置非法都会在启动时抛出。
    /// 健康监控只读取配置，不参与业务配置的写回/重载。
    /// </para>
    /// </summary>
    public static IServiceCollection AddHealthMonitor(this IServiceCollection services)
    {
        services.TryAddSingleton(provider =>
        {
            var logger = provider.GetRequiredService<ILogger>();
            var config = new ConfigLoader<HealthMonitorConfig>(logger, HealthMonitorConfig.DefaultFileName).Value;

            return new HealthMonitor(
                provider.GetRequiredService<DiscordSocketClient>(),
                logger,
                config);
        });

        return services;
    }

    /// <summary>
    /// 注册健康监控（从已注册的主配置 <see cref="ConfigLoader{T}"/> 提取 <see cref="HealthConfig"/>，无需单独的 <c>appsettings.health.json</c>）。
    /// </summary>
    public static IServiceCollection AddHealthMonitor<TConfig>(
        this IServiceCollection services,
        Func<TConfig, HealthConfig> selector)
        where TConfig : class, IValidatableObject, new()
    {
        ArgumentNullException.ThrowIfNull(selector);

        services.TryAddSingleton(provider =>
        {
            var logger = provider.GetRequiredService<ILogger>();
            var rootConfig = provider.GetRequiredService<ConfigLoader<TConfig>>().Value;
            var healthConfig = selector(rootConfig);

            return new HealthMonitor(
                provider.GetRequiredService<DiscordSocketClient>(),
                logger,
                healthConfig);
        });

        return services;
    }

    /// <summary>
    /// 注册健康监控（适用于实现 <see cref="IBotConfig"/> 的标准主配置，自动读取 <see cref="IBotConfig.HealthConfig"/> 并接线本地回退通知器）。
    /// </summary>
    public static IServiceCollection AddHealthMonitor<TConfig>(this IServiceCollection services)
        where TConfig : class, IBotConfig, IValidatableObject, new()
    {
        services.AddOpsAlertNotifier<TConfig>();
        services.TryAddSingleton<HealthFallbackSink>(provider =>
        {
            var configLoader = provider.GetRequiredService<ConfigLoader<TConfig>>();
            return new HealthFallbackSink(
                provider.GetRequiredService<ILogger>(),
                provider.GetRequiredService<IOpsAlertNotifier>(),
                () => configLoader.Value.HealthConfig.Fallback);
        });
        services.TryAddSingleton(provider =>
        {
            var logger = provider.GetRequiredService<ILogger>();
            var rootConfig = provider.GetRequiredService<ConfigLoader<TConfig>>().Value;
            var fallbackSink = provider.GetRequiredService<HealthFallbackSink>();

            return new HealthMonitor(
                provider.GetRequiredService<DiscordSocketClient>(),
                logger,
                rootConfig.HealthConfig,
                reporterOptions: null,
                fallbackSink: fallbackSink);
        });

        return services;
    }
}
