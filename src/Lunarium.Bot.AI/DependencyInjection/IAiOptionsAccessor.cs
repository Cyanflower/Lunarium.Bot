using Microsoft.Extensions.Options;

namespace Lunarium.Bot.AI.DependencyInjection;

/// <summary>
///     统一的 <see cref="AiOptions"/> 动态访问抽象：
///     支持标准 <see cref="IOptionsMonitor{TOptions}"/> 以及外部热更新配置源（如 <see cref="AiConfig"/>）。
/// </summary>
internal interface IAiOptionsAccessor
{
    AiOptions CurrentValue { get; }
}

internal sealed class OptionsMonitorAiOptionsAccessor : IAiOptionsAccessor
{
    private readonly IOptionsMonitor<AiOptions> _monitor;

    public OptionsMonitorAiOptionsAccessor(IOptionsMonitor<AiOptions> monitor)
    {
        _monitor = monitor;
    }

    public AiOptions CurrentValue => _monitor.CurrentValue;
}

internal sealed class DynamicAiConfigOptionsAccessor : IAiOptionsAccessor
{
    private readonly Func<AiConfig> _configAccessor;

    public DynamicAiConfigOptionsAccessor(Func<AiConfig> configAccessor)
    {
        _configAccessor = configAccessor;
    }

    public AiOptions CurrentValue => _configAccessor().ToAiOptions();
}
