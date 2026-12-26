using System.Collections.Immutable;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Logging;

namespace Lunarium.Bot.DataCenter;

/// <summary>
/// DataCenter 强类型配置加载器（继承自 Framework <see cref="ConfigLoader{T}"/>）。
/// <para>
/// 在 <see cref="OnConfigApplied"/> 中以不可变快照原子替换派生频道集合并同步 <see cref="Credit"/>，
/// 消除旧实现原地修改 <see cref="HashSet{T}"/> 的并发读写隐患。
/// </para>
/// </summary>
public sealed class DataCenterConfigLoader : ConfigLoader<DataCenterConfig>
{
    private readonly ILogger _logger;
    private ImmutableHashSet<ulong> _analysisChannelSet = ImmutableHashSet<ulong>.Empty;
    private ImmutableHashSet<ulong> _validChannelSet = ImmutableHashSet<ulong>.Empty;
    private ImmutableHashSet<ulong> _deployGuildIds = ImmutableHashSet<ulong>.Empty;
    private ImmutableHashSet<ulong> _scanGuildIds = ImmutableHashSet<ulong>.Empty;

    public DataCenterConfigLoader(ILogger logger)
        : base(logger)
    {
        _logger = logger.ForContext("DataCenterConfigLoader");
        ApplyDerivedState(Value);
    }

    public DataCenterConfigLoader(ILogger logger, string fileName)
        : base(logger, fileName)
    {
        _logger = logger.ForContext("DataCenterConfigLoader");
        ApplyDerivedState(Value);
    }

    /// <summary>所有配置了分析报告的分类频道 ID 集合（不可变线程安全快照）。</summary>
    public IReadOnlySet<ulong> AnalysisChannelSet => Volatile.Read(ref _analysisChannelSet);

    /// <summary>所有启用扫描服务器下的有效作品频道 ID 集合（不可变线程安全快照）。</summary>
    public IReadOnlySet<ulong> ValidChannelSet => Volatile.Read(ref _validChannelSet);

    /// <summary>已配置的全部部署服务器 ID 集合（不可变线程安全快照）。</summary>
    public IReadOnlySet<ulong> DeployGuildIds => Volatile.Read(ref _deployGuildIds);

    /// <summary>启用扫描且配置了有效频道的服务器 ID 集合（不可变线程安全快照）。</summary>
    public IReadOnlySet<ulong> ScanGuildIds => Volatile.Read(ref _scanGuildIds);

    /// <summary>从磁盘热重载配置并返回频道集合变更摘要。</summary>
    public (bool Success, string Message) ReloadWithSummary()
    {
        var oldAnalysis = Volatile.Read(ref _analysisChannelSet);
        var oldValid = Volatile.Read(ref _validChannelSet);

        if (!TryReload())
        {
            return (false, "配置文件重载或校验失败，已继续使用旧配置（请查看日志详情）。");
        }

        var newAnalysis = Volatile.Read(ref _analysisChannelSet);
        var newValid = Volatile.Read(ref _validChannelSet);

        var changes = new List<string>(2);
        var analysisDelta = FormatDelta("分析频道", oldAnalysis, newAnalysis);
        if (analysisDelta is not null)
        {
            changes.Add(analysisDelta);
        }

        var validDelta = FormatDelta("有效频道", oldValid, newValid);
        if (validDelta is not null)
        {
            changes.Add(validDelta);
        }

        var message = changes.Count > 0
            ? $"配置更新成功 - {string.Join("; ", changes)}"
            : "配置更新成功 - 频道集合无变化";
        return (true, message);
    }

    protected override void OnConfigApplied(DataCenterConfig config)
    {
        ApplyDerivedState(config);
    }

    private void ApplyDerivedState(DataCenterConfig config)
    {
        var analysisSet = config.GuildConfigs.Values
            .Where(g => g.Analysis is not null)
            .SelectMany(g => g.Analysis!.CategoryChannels.Values)
            .ToImmutableHashSet();

        var validSet = config.GuildConfigs.Values
            .Where(g => g.EnableScan)
            .SelectMany(g => g.ValidChannels.Values)
            .ToImmutableHashSet();

        var deployGuilds = config.GuildConfigs.Keys.ToImmutableHashSet();

        var scanGuilds = config.GuildConfigs
            .Where(kv => kv.Value.EnableScan && kv.Value.ValidChannels.Count > 0)
            .Select(kv => kv.Key)
            .ToImmutableHashSet();

        Volatile.Write(ref _analysisChannelSet, analysisSet);
        Volatile.Write(ref _validChannelSet, validSet);
        Volatile.Write(ref _deployGuildIds, deployGuilds);
        Volatile.Write(ref _scanGuildIds, scanGuilds);

        Credit.Configure(config.CreditConfig);

        _logger.Info(
            "配置派生状态已应用: DeployGuilds={DeployCount}, ScanGuilds={ScanCount}, ValidChannels={ValidCount}, AnalysisChannels={AnalysisCount}",
            deployGuilds.Count,
            scanGuilds.Count,
            validSet.Count,
            analysisSet.Count);
    }

    private static string? FormatDelta(string label, ImmutableHashSet<ulong> oldSet, ImmutableHashSet<ulong> newSet)
    {
        var removed = oldSet.Except(newSet).Count;
        var added = newSet.Except(oldSet).Count;
        if (removed == 0 && added == 0)
        {
            return null;
        }

        return $"{label}: 移除 {removed} 个, 添加 {added} 个";
    }
}
