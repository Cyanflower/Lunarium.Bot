using Lunarium.Common.Caching;
using Lunarium.Logging;

namespace Lunarium.Bot.Archive.Archiver;

/// <summary>
/// 临时锁帖的内存索引与持久化。
/// <para>
/// 所有内存状态由同一把 <see cref="_gate"/> 保护；构造落盘文档与调用
/// <see cref="JsonDocumentStore{T}.Set"/> 必须在同一个锁内完成，避免锁外写竞态。
/// 实际写盘走调用方在锁外 <c>await FlushAsync()</c>，保证操作不丢。
/// </para>
/// </summary>
public sealed class ThreadLockService : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly JsonDocumentStore<ThreadLockDocument> _store;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Dictionary<ulong, ThreadLockEntry>> _guilds = new();

    public ThreadLockService(
        ILogger logger,
        JsonDocumentStore<ThreadLockDocument> store)
    {
        _logger = logger.ForContext("ThreadLock");
        _store = store;

        var document = _store.Read();

        foreach (var guild in document.Guilds ?? [])
        {
            var threads = new Dictionary<ulong, ThreadLockEntry>();
            foreach (var entry in guild.Threads ?? [])
            {
                threads[entry.ThreadId] = entry;
            }

            _guilds[guild.GuildId] = threads;
        }

        _logger.Info("临时锁帖已加载: {GuildCount} 个服务器, {EntryCount} 条记录",
            _guilds.Count, _guilds.Values.Sum(bucket => bucket.Count));
    }

    /// <summary>
    /// 新增或覆盖一条锁帖记录（同一 <see cref="ThreadLockEntry.ThreadId"/> 覆盖更新）。
    /// <para>
    /// 每次调用都视为一次新的锁定动作：无论 <paramref name="onlyExtendExpiration"/> 是否为 <c>true</c>，
    /// 都会重置 <see cref="ThreadLockEntry.UnlockAttempts"/> 与 <see cref="ThreadLockEntry.NextRetryAt"/>。
    /// 这样可以避免上一轮自动解锁失败留下的退避状态阻塞新的到期时间，或让新的锁定周期提前触发耗尽告警。
    /// </para>
    /// </summary>
    public async Task<ThreadLockUpsertResult> AddOrUpdateAsync(
        ulong guildId,
        ThreadLockEntry entry,
        bool onlyExtendExpiration,
        CancellationToken cancellationToken)
    {
        ThreadLockEntry? previous;
        ThreadLockEntry effective;

        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var bucket))
            {
                bucket = new Dictionary<ulong, ThreadLockEntry>();
                _guilds[guildId] = bucket;
            }

            bucket.TryGetValue(entry.ThreadId, out previous);

            var updated = entry.Clone();

            if (onlyExtendExpiration && previous is not null)
            {
                // null 表示永久，优先级最高；否则保留更晚的到期时间。
                if (previous.ExpireAt is null
                    || (updated.ExpireAt is { } newExpireAt && previous.ExpireAt > newExpireAt))
                {
                    updated.ExpireAt = previous.ExpireAt;
                }
            }

            // 新的锁定动作开启新一轮自动解锁重试。
            updated.UnlockAttempts = 0;
            updated.NextRetryAt = null;

            // 内部只保存私有副本，返回的也是快照，避免调用方改到内存状态而绕过持久化。
            bucket[entry.ThreadId] = updated;
            effective = updated.Clone();
            previous = previous?.Clone();
            SaveLocked();
        }

        await _store.FlushAsync();
        return new ThreadLockUpsertResult(previous is not null, effective, previous);
    }

    /// <summary>
    /// 移除一条锁帖记录。
    /// 指定 <paramref name="expectedLockedAt"/> 时仅在记录未被并发覆写（<see cref="ThreadLockEntry.LockedAt"/> 一致）时移除。
    /// </summary>
    public async Task<ThreadLockRemoveResult> RemoveAsync(
        ulong guildId,
        ulong threadId,
        CancellationToken cancellationToken,
        DateTimeOffset? expectedLockedAt = null)
    {
        ThreadLockEntry? entry = null;
        var removed = false;

        lock (_gate)
        {
            if (_guilds.TryGetValue(guildId, out var bucket)
                && bucket.TryGetValue(threadId, out var existing)
                && (expectedLockedAt is null || existing.LockedAt == expectedLockedAt.Value))
            {
                entry = existing.Clone();
                bucket.Remove(threadId);
                if (bucket.Count == 0)
                {
                    _guilds.Remove(guildId);
                }

                SaveLocked();
                removed = true;
            }
        }

        if (removed)
        {
            await _store.FlushAsync();
        }

        return new ThreadLockRemoveResult(removed, entry);
    }

    /// <summary>
    /// 列出本服的全部锁帖记录（含已到期但尚未完成自动解锁的记录），按锁定时间降序。
    /// <para>
    /// <b>不会</b>因为 <see cref="ThreadLockEntry.ExpireAt"/> 已过就静默删除：
    /// 必须等自动解锁执行成功或重试耗尽后才移除，否则列表与 Discord 真实状态会不一致。
    /// </para>
    /// </summary>
    public IReadOnlyList<ThreadLockEntry> ListActive(ulong guildId, ulong? authorId = null)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var bucket))
            {
                return [];
            }

            IEnumerable<ThreadLockEntry> query = bucket.Values;
            if (authorId is { } id)
            {
                query = query.Where(entry => entry.AuthorId == id);
            }

            return query
                .OrderByDescending(entry => entry.LockedAt)
                .ThenByDescending(entry => entry.ThreadId)
                .Select(entry => entry.Clone())
                .ToList();
        }
    }

    /// <summary>取本服到期且可尝试自动解锁的记录快照。</summary>
    public IReadOnlyList<ThreadLockEntry> GetDueUnlocks(ulong guildId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var bucket))
            {
                return [];
            }

            return bucket.Values
                .Where(entry => entry.ExpireAt is { } expireAt
                                && expireAt <= now
                                && (entry.NextRetryAt is null || entry.NextRetryAt <= now))
                .OrderBy(entry => entry.ExpireAt)
                .ThenBy(entry => entry.ThreadId)
                .Select(entry => entry.Clone())
                .ToList();
        }
    }

    /// <summary>
    /// 记录一次自动解锁失败：未耗尽时推迟到 <paramref name="nextRetryAt"/> 再试，耗尽时移除记录。
    /// 指定 <paramref name="expectedLockedAt"/> 时，若记录已被并发覆写或移除则直接跳过。
    /// </summary>
    public async Task<ThreadLockUnlockFailureResult> RecordUnlockFailureAsync(
        ulong guildId,
        ulong threadId,
        DateTimeOffset nextRetryAt,
        int maxAttempts,
        CancellationToken cancellationToken,
        DateTimeOffset? expectedLockedAt = null)
    {
        ThreadLockEntry? entrySnapshot = null;
        var exhausted = false;
        var attempts = 0;
        var changed = false;

        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var bucket)
                || !bucket.TryGetValue(threadId, out var entry)
                || (expectedLockedAt is { } expected && entry.LockedAt != expected))
            {
                return new ThreadLockUnlockFailureResult(false, 0, null);
            }

            entry.UnlockAttempts++;
            attempts = entry.UnlockAttempts;

            if (attempts >= maxAttempts)
            {
                exhausted = true;
                bucket.Remove(threadId);
                if (bucket.Count == 0)
                {
                    _guilds.Remove(guildId);
                }
            }
            else
            {
                entry.NextRetryAt = nextRetryAt;
            }

            entrySnapshot = entry.Clone();
            changed = true;
            SaveLocked();
        }

        if (changed)
        {
            await _store.FlushAsync();
        }

        return new ThreadLockUnlockFailureResult(exhausted, attempts, entrySnapshot);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _store.FlushAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "刷新临时锁帖缓存失败");
        }
    }

    private void SaveLocked()
    {
        try
        {
            var document = new ThreadLockDocument
            {
                Guilds = _guilds.Select(pair => new ThreadLockGuildEntry
                {
                    GuildId = pair.Key,
                    Threads = pair.Value.Values.ToList()
                }).ToList()
            };

            _store.Set(document);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "保存临时锁帖缓存失败");
        }
    }
}
