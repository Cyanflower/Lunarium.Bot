using System.Collections.Concurrent;
using Lunarium.Bot.HealthMonitor.Registry;

namespace Lunarium.Bot.HealthMonitor.Dashboard;

/// <summary>
/// 展示板脏标记缓冲队列（零外部依赖，解耦 <c>BotRegistryService</c> / <c>HostMetricsService</c> 与 <c>DashboardRenderer</c>）。
/// </summary>
public sealed class DashboardDirtyQueue : IDashboardNotifier
{
    private readonly ConcurrentDictionary<string, byte> _dirtyBots = new(StringComparer.Ordinal);
    private int _systemDirty;
    private int _panelsDirty;

    /// <summary>任意 Bot、附属面板或系统面板被标脏时触发（供防抖刷新器订阅）。</summary>
    public event Action? Dirtied;

    public void MarkBotDirty(string botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return;
        }

        _dirtyBots[botId.Trim()] = 0;
        Dirtied?.Invoke();
    }

    public void MarkSystemDirty()
    {
        Interlocked.Exchange(ref _systemDirty, 1);
        Dirtied?.Invoke();
    }

    public void MarkPanelsDirty()
    {
        Interlocked.Exchange(ref _panelsDirty, 1);
        Dirtied?.Invoke();
    }

    /// <summary>原子拉取并清空当前所有脏标记。</summary>
    public (bool SystemDirty, bool PanelsDirty, IReadOnlyList<string> DirtyBotIds) Drain()
    {
        var systemDirty = Interlocked.Exchange(ref _systemDirty, 0) != 0;
        var panelsDirty = Interlocked.Exchange(ref _panelsDirty, 0) != 0;
        if (_dirtyBots.IsEmpty)
        {
            return (systemDirty, panelsDirty, []);
        }

        var keys = new List<string>();
        foreach (var key in _dirtyBots.Keys)
        {
            if (_dirtyBots.TryRemove(key, out _))
            {
                keys.Add(key);
            }
        }

        return (systemDirty, panelsDirty, keys);
    }
}
