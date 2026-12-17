using System.ComponentModel.DataAnnotations;
using Discord.Interactions;
using Lunarium.Bot.Framework.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lunarium.Bot.AI.Interaction;

/// <summary>
/// <c>Lunarium.Bot.AI.Interaction</c> DI 与交互模块注册扩展。
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// 注册通用 LLM 维护交互所需服务（适用于实现 <see cref="IAiConfigHost"/> 的标准 <c>BotConfig&lt;T&gt;</c>）。
    /// <para>
    /// 前提：私有容器中已注册 <c>ILogger</c>、<c>ConfigLoader&lt;TConfig&gt;</c>、<c>SessionManager</c>、
    /// <c>Notifier</c> 与 <c>AddLunariumAi(...)</c>。
    /// </para>
    /// </summary>
    public static IServiceCollection AddLunariumAiInteraction<TConfig>(this IServiceCollection services)
        where TConfig : class, IAiConfigHost, IValidatableObject, new()
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IAiConfigStore>(sp =>
            new ConfigLoaderAiConfigStore<TConfig>(sp.GetRequiredService<ConfigLoader<TConfig>>()));
        services.TryAddSingleton<AiKeyEntryNotifier>();
        return services;
    }

    /// <summary>
    /// 注册通用 LLM 维护交互所需服务（自定义 <see cref="IAiConfigStore"/> 适配工厂，便于非标准配置项目接入）。
    /// </summary>
    public static IServiceCollection AddLunariumAiInteraction(
        this IServiceCollection services,
        Func<IServiceProvider, IAiConfigStore> storeFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(storeFactory);

        services.TryAddSingleton(storeFactory);
        services.TryAddSingleton<AiKeyEntryNotifier>();
        return services;
    }

    /// <summary>
    /// 向 <see cref="InteractionService"/> 注册通用 <c>/llm配置</c> 交互模块（含编辑面板、状态与密钥管理）。
    /// </summary>
    public static Task<ModuleInfo> AddLunariumAiInteractionModulesAsync(
        this InteractionService interactions,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(interactions);
        ArgumentNullException.ThrowIfNull(services);

        return interactions.AddModuleAsync<AiMaintenanceModule>(services);
    }
}
