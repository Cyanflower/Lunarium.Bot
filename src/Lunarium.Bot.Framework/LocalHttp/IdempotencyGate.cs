using System.Collections.Concurrent;

namespace Lunarium.Bot.Framework.LocalHttp;

/// <summary>
/// 按 key 提供 singleflight 与短时结果缓存的幂等门控。
/// <para>
/// 同一 key 正在执行时，后续调用共享同一个底层 Task；等待方取消不会影响底层执行。
/// 仅缓存 2xx 成功结果（200–299），异常与所有非 2xx 结果（含 4xx / 5xx）均不缓存。
/// </para>
/// </summary>
public sealed class IdempotencyGate<TRes>
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;

    public IdempotencyGate(TimeSpan? ttl = null, int maxEntries = 4096)
    {
        _ttl = ttl ?? DefaultTtl;

        if (_ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), _ttl, "ttl 必须大于 0。");
        }

        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxEntries), maxEntries, "maxEntries 必须大于 0。");
        }

        _maxEntries = maxEntries;
    }

    /// <summary>
    /// 以 <paramref name="key"/> 为幂等键执行 <paramref name="action"/>。
    /// </summary>
    /// <param name="key">幂等键，不能为空或空白。</param>
    /// <param name="action">实际执行体；底层任务只使用 <paramref name="executionToken"/>。</param>
    /// <param name="callerToken">当前等待方的取消令牌，只取消本次等待，不取消底层任务。</param>
    /// <param name="executionToken">底层执行使用的取消令牌。</param>
    public async Task<RpcResult<TRes>> ExecuteAsync(
        string key,
        Func<CancellationToken, Task<RpcResult<TRes>>> action,
        CancellationToken callerToken,
        CancellationToken executionToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(action);
        callerToken.ThrowIfCancellationRequested();

        while (true)
        {
            var entry = _entries.GetOrAdd(key, static _ => new Entry());

            if (Volatile.Read(ref entry.Completed))
            {
                if (entry.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    return await entry.Task.WaitAsync(callerToken);
                }

                RemoveIfSame(key, entry);
                continue;
            }

            Task<RpcResult<TRes>> task;
            TaskCompletionSource<RpcResult<TRes>>? startTcs = null;

            lock (entry)
            {
                // GetOrAdd 期间可能已被失败清理/过期清理移除，必须确认仍是字典中的实例。
                if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
                {
                    continue;
                }

                if (entry.Completed)
                {
                    if (entry.ExpiresAt > DateTimeOffset.UtcNow)
                    {
                        task = entry.Task;
                    }
                    else
                    {
                        RemoveIfSame(key, entry);
                        continue;
                    }
                }
                else if (entry.Task is null)
                {
                    var tcs = new TaskCompletionSource<RpcResult<TRes>>(
                        TaskCreationOptions.RunContinuationsAsynchronously);

                    // 先发布 Task 再在锁外启动执行，避免持锁期间跑同步代码或造成重入死锁。
                    entry.Task = tcs.Task;
                    startTcs = tcs;
                    task = tcs.Task;
                }
                else
                {
                    task = entry.Task;
                }
            }

            if (startTcs is not null)
            {
                Cleanup(entry);
                _ = ExecuteAndCompleteAsync(key, entry, action, executionToken, startTcs);
            }

            return await task.WaitAsync(callerToken);
        }
    }

    private async Task ExecuteAndCompleteAsync(
        string key,
        Entry entry,
        Func<CancellationToken, Task<RpcResult<TRes>>> action,
        CancellationToken executionToken,
        TaskCompletionSource<RpcResult<TRes>> tcs)
    {
        RpcResult<TRes> result;

        try
        {
            result = await action(executionToken);
        }
        catch (Exception ex)
        {
            RemoveIfSame(key, entry);
            tcs.TrySetException(ex);
            // 若所有等待方都已提前取消，标记异常已被观察，避免触发 UnobservedTaskException。
            _ = tcs.Task.Exception;
            return;
        }

        try
        {
            var statusCode = (int)result.StatusCode;
            if (statusCode is < 200 or >= 300)
            {
                RemoveIfSame(key, entry);
                tcs.TrySetResult(result);
                return;
            }

            entry.ExpiresAt = DateTimeOffset.UtcNow + _ttl;
            Volatile.Write(ref entry.Completed, true);
            Cleanup(entry);
            tcs.TrySetResult(result);
        }
        catch (Exception ex)
        {
            RemoveIfSame(key, entry);
            tcs.TrySetException(ex);
            _ = tcs.Task.Exception;
        }
    }

    /// <summary>
    /// 惰性清理：移除已过期条目；若已完成条目数超出容量，按最早过期时间淘汰。
    /// 不驱逐未完成任务，也不淘汰 <paramref name="except"/> 指向的当前条目。
    /// </summary>
    private void Cleanup(Entry? except)
    {
        var now = DateTimeOffset.UtcNow;
        var completed = new List<KeyValuePair<string, Entry>>();
        var completedCount = 0;

        foreach (var pair in _entries)
        {
            if (!Volatile.Read(ref pair.Value.Completed))
            {
                continue;
            }

            if (pair.Value.ExpiresAt <= now)
            {
                RemoveIfSame(pair.Key, pair.Value);
                continue;
            }

            completedCount++;

            if (!ReferenceEquals(pair.Value, except))
            {
                completed.Add(pair);
            }
        }

        var excess = completedCount - _maxEntries;
        if (excess <= 0)
        {
            return;
        }

        completed.Sort(static (a, b) => a.Value.ExpiresAt.CompareTo(b.Value.ExpiresAt));

        foreach (var pair in completed)
        {
            if (excess <= 0)
            {
                break;
            }

            if (RemoveIfSame(pair.Key, pair.Value))
            {
                excess--;
            }
        }
    }

    private bool RemoveIfSame(string key, Entry entry)
    {
        return _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
    }

    private sealed class Entry
    {
        public Task<RpcResult<TRes>> Task = null!;
        public DateTimeOffset ExpiresAt;
        public bool Completed;
    }
}
