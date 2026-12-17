using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.Configuration;

namespace Lunarium.Bot.AI.Interaction;

/// <summary>
/// 声明 Bot 根配置同时具备 <see cref="IBotConfig"/> 公共配置节与 <see cref="AI.AiConfig"/>，
/// 供 <see cref="ServiceCollectionExtensions.AddLunariumAiInteraction{TConfig}"/> 零样板接入。
/// </summary>
public interface IAiConfigHost : IBotConfig
{
    AiConfig AiConfig { get; set; }
}

/// <summary>
/// 对具体 Bot 根配置 <c>ConfigLoader&lt;TConfig&gt;</c> 的薄适配器：
/// 仅暴露 <see cref="AiConfig"/> 读写与 <see cref="DeployerConfig"/> 只读视图，屏蔽具体服务器配置类型。
/// </summary>
public interface IAiConfigStore
{
    AiConfig CurrentAiConfig { get; }

    DeployerConfig CurrentDeployerConfig { get; }

    /// <summary>以磁盘最新配置为基线，仅修改 <see cref="AiConfig"/> 并原子校验写回。</summary>
    IReadOnlyList<string> TryUpdateAiConfig(Action<AiConfig> mutate);
}

internal sealed class ConfigLoaderAiConfigStore<TConfig> : IAiConfigStore
    where TConfig : class, IAiConfigHost, IValidatableObject, new()
{
    private readonly ConfigLoader<TConfig> _configLoader;

    public ConfigLoaderAiConfigStore(ConfigLoader<TConfig> configLoader)
    {
        ArgumentNullException.ThrowIfNull(configLoader);
        _configLoader = configLoader;
    }

    public AiConfig CurrentAiConfig => _configLoader.Value.AiConfig;

    public DeployerConfig CurrentDeployerConfig => _configLoader.Value.DeployerConfig;

    public IReadOnlyList<string> TryUpdateAiConfig(Action<AiConfig> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);

        return _configLoader.TryUpdate(root =>
        {
            root.AiConfig ??= new AiConfig();
            mutate(root.AiConfig);
        });
    }
}
