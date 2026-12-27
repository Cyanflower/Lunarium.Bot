using System.Collections.Concurrent;

namespace Lunarium.Bot.DataCenter.Rpc;

/// <summary>
/// 外部作品更新 RPC 的短时内存待标记消息表。
/// <para>
/// 用于消除「同机 RPC 先于 Discord Gateway 事件到达并写入 <c>message_main</c>」的毫秒级竞态：
/// RPC 在执行 <c>UPDATE message_main SET is_update = TRUE</c> 前先登记 <c>messageId</c>；
/// 若未命中（消息尚未入库）则保留，由 <c>MessageProcess</c> 入库时置 <c>IsUpdate = true</c> 或在提交后复查补偿。
/// </para>
/// </summary>
internal sealed class PendingWorkUpdateMessageTracker
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private const int DefaultMaxEntries = 4096;

    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _pending = new();
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly Func<DateTimeOffset> _utcNow;

    public PendingWorkUpdateMessageTracker(
        TimeSpan? ttl = null,
        int maxEntries = DefaultMaxEntries,
        Func<DateTimeOffset>? utcNow = null)
    {
        var effectiveTtl = ttl ?? DefaultTtl;
        if (effectiveTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), effectiveTtl, "ttl 必须大于 0。");
        }

        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "maxEntries 必须大于 0。");
        }

        _ttl = effectiveTtl;
        _maxEntries = maxEntries;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    internal int Count => _pending.Count;

    /// <summary>将消息 ID 登记为待标记作品更新（重复登记会刷新过期时间）。</summary>
    public void MarkPending(ulong messageId)
    {
        if (messageId == 0)
        {
            return;
        }

        var now = _utcNow();
        Cleanup(now, excludeMessageId: messageId);
        _pending[messageId] = now + _ttl;
    }

    /// <summary>
    /// 检查消息 ID 是否处于待标记状态（命中且未过期时不移除，以便数据库重试复用）。
    /// </summary>
    public bool IsPending(ulong messageId)
    {
        if (messageId == 0)
        {
            return false;
        }

        if (!_pending.TryGetValue(messageId, out var expiresAt))
        {
            return false;
        }

        if (expiresAt > _utcNow())
        {
            return true;
        }

        _pending.TryRemove(new KeyValuePair<ulong, DateTimeOffset>(messageId, expiresAt));
        return false;
    }

    /// <summary>移除已完成标记（或事务失败需清理）的消息 ID。</summary>
    public void Complete(ulong messageId)
    {
        if (messageId == 0)
        {
            return;
        }

        _pending.TryRemove(messageId, out _);
    }

    private void Cleanup(DateTimeOffset now, ulong excludeMessageId)
    {
        var active = new List<KeyValuePair<ulong, DateTimeOffset>>();
        var activeCount = 0;

        foreach (var pair in _pending)
        {
            if (pair.Value <= now)
            {
                _pending.TryRemove(pair);
                continue;
            }

            activeCount++;
            if (pair.Key != excludeMessageId)
            {
                active.Add(pair);
            }
        }

        // 预留 1 个槽位给即将写入的新条目（若它当前不在表中）。
        var projectedCount = _pending.ContainsKey(excludeMessageId) ? activeCount : activeCount + 1;
        var excess = projectedCount - _maxEntries;
        if (excess <= 0)
        {
            return;
        }

        active.Sort(static (a, b) => a.Value.CompareTo(b.Value));
        foreach (var pair in active)
        {
            if (excess <= 0)
            {
                break;
            }

            if (_pending.TryRemove(pair))
            {
                excess--;
            }
        }
    }
}
