using Lunarium.Common.Caching;
using Lunarium.Logging;

namespace Lunarium.Bot.Archive.Archiver;

/// <summary>
/// 优先归档的内存索引与持久化。
/// <para>
/// 所有内存状态由同一把 <see cref="_gate"/> 保护；构造落盘文档与调用
/// <see cref="JsonDocumentStore{T}.Set"/> 必须在同一个锁内完成，避免锁外写竞态。
/// 实际写盘走调用方在锁外 <c>await FlushAsync()</c>，保证操作不丢。
/// </para>
/// </summary>
public sealed class PriorityArchiveService : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly JsonDocumentStore<PriorityArchiveDocument> _store;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Dictionary<ulong, PriorityArchiveEntry>> _guilds = new();

    public PriorityArchiveService(
        ILogger logger,
        JsonDocumentStore<PriorityArchiveDocument> store)
    {
        _logger = logger.ForContext("PriorityArchive");
        _store = store;

        var document = _store.Read();

        foreach (var guild in document.Guilds ?? [])
        {
            var threads = new Dictionary<ulong, PriorityArchiveEntry>();
            foreach (var entry in guild.Threads ?? [])
            {
                threads[entry.ThreadId] = entry;
            }

            _guilds[guild.GuildId] = threads;
        }

        _logger.Info("优先归档已加载: {GuildCount} 个服务器, {EntryCount} 条记录",
            _guilds.Count, _guilds.Values.Sum(bucket => bucket.Count));
    }

    /// <summary>新增或覆盖一条优先归档记录（同一 <see cref="PriorityArchiveEntry.ThreadId"/> 覆盖更新）。</summary>
    public async Task<PriorityArchiveUpsertResult> AddOrUpdateAsync(
        ulong guildId,
        PriorityArchiveEntry entry,
        CancellationToken cancellationToken)
    {
        PriorityArchiveEntry? previous;

        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var bucket))
            {
                bucket = new Dictionary<ulong, PriorityArchiveEntry>();
                _guilds[guildId] = bucket;
            }

            bucket.TryGetValue(entry.ThreadId, out previous);
            bucket[entry.ThreadId] = entry;
            SaveLocked();
        }

        await _store.FlushAsync();
        return new PriorityArchiveUpsertResult(previous is not null, previous);
    }

    /// <summary>移除一条优先归档记录。</summary>
    public async Task<PriorityArchiveRemoveResult> RemoveAsync(
        ulong guildId,
        ulong threadId,
        CancellationToken cancellationToken)
    {
        PriorityArchiveEntry? entry = null;
        var removed = false;

        lock (_gate)
        {
            if (_guilds.TryGetValue(guildId, out var bucket)
                && bucket.TryGetValue(threadId, out entry))
            {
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

        return new PriorityArchiveRemoveResult(removed, entry);
    }

    /// <summary>
    /// 取本服当前有效的优先归档映射（ThreadId → Entry），顺带清理到期条目。
    /// 返回的是只读快照，调用方后续读取不受内存变动影响。
    /// </summary>
    public IReadOnlyDictionary<ulong, PriorityArchiveEntry> GetActiveMapAndPrune(
        ulong guildId,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var bucket))
            {
                return new Dictionary<ulong, PriorityArchiveEntry>();
            }

            if (RemoveExpiredLocked(guildId, bucket, now))
            {
                SaveLocked();
            }

            return new Dictionary<ulong, PriorityArchiveEntry>(bucket);
        }
    }

    /// <summary>列出本服当前有效的优先归档条目，按添加时间降序；可只筛选某个作者。</summary>
    public IReadOnlyList<PriorityArchiveEntry> ListActive(
        ulong guildId,
        DateTimeOffset now,
        ulong? authorId = null)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var bucket))
            {
                return [];
            }

            if (RemoveExpiredLocked(guildId, bucket, now))
            {
                SaveLocked();
            }

            IEnumerable<PriorityArchiveEntry> query = bucket.Values;
            if (authorId is { } id)
            {
                query = query.Where(entry => entry.AuthorId == id);
            }

            return query
                .OrderByDescending(entry => entry.AddedAt)
                .ThenByDescending(entry => entry.ThreadId)
                .ToList();
        }
    }

    /// <summary>O(1) 判断某帖子当前是否仍在优先归档列表中且未过期。</summary>
    public bool IsStillActive(ulong guildId, ulong threadId, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _guilds.TryGetValue(guildId, out var bucket)
                   && bucket.TryGetValue(threadId, out var entry)
                   && (entry.ExpireAt is not { } expireAt || expireAt > now);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _store.FlushAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "刷新优先归档缓存失败");
        }
    }

    private bool RemoveExpiredLocked(
        ulong guildId,
        Dictionary<ulong, PriorityArchiveEntry> bucket,
        DateTimeOffset now)
    {
        var expired = bucket
            .Where(pair => pair.Value.ExpireAt is { } expireAt && expireAt <= now)
            .Select(pair => pair.Key)
            .ToList();

        if (expired.Count == 0)
        {
            return false;
        }

        foreach (var threadId in expired)
        {
            bucket.Remove(threadId);
        }

        if (bucket.Count == 0)
        {
            _guilds.Remove(guildId);
        }

        return true;
    }

    private void SaveLocked()
    {
        try
        {
            var document = new PriorityArchiveDocument
            {
                Guilds = _guilds.Select(pair => new PriorityArchiveGuildEntry
                {
                    GuildId = pair.Key,
                    Threads = pair.Value.Values.ToList()
                }).ToList()
            };

            _store.Set(document);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "保存优先归档缓存失败");
        }
    }
}
