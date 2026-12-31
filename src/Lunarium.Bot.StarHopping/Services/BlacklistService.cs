using Lunarium.Bot.StarHopping.Model;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.Services;

/// <summary>
/// 全局黑名单的内存索引与持久化。所有修改通过 <see cref="DocumentStore{T}.Update"/> 原子完成并立即刷盘。
/// </summary>
public sealed class BlacklistService
{
    public const int MaxReasonLength = 500;

    private readonly ILogger _logger;
    private readonly DocumentStore<BlacklistDocument> _store;
    private readonly BlacklistPersistenceMonitor? _persistenceMonitor;

    public BlacklistService(
        ILogger logger,
        DocumentStore<BlacklistDocument> store,
        BlacklistPersistenceMonitor? persistenceMonitor = null)
    {
        _logger = logger.ForContext("Services.BlacklistService");
        _store = store;
        _persistenceMonitor = persistenceMonitor;
    }

    /// <summary>返回用户当前有效的黑名单条目；过期条目视为不生效（不依赖定时清理）。</summary>
    public BlacklistEntry? GetActive(ulong userId, DateTimeOffset now)
    {
        var entry = _store.Read().Entries.FirstOrDefault(e => e.UserId == userId);
        if (entry is null)
        {
            return null;
        }

        if (entry.ExpiresAtUtc is { } expiresAt && expiresAt <= now)
        {
            return null;
        }

        return entry.Clone();
    }

    /// <summary>新增或覆盖一条全局黑名单记录；<paramref name="expiresAtUtc"/> 为 <c>null</c> 表示永久。</summary>
    public async Task<BlacklistEntry> AddOrUpdateAsync(
        ulong userId,
        string reason,
        DateTimeOffset? expiresAtUtc,
        ulong addedBy,
        DateTimeOffset now)
    {
        var entry = new BlacklistEntry
        {
            UserId = userId,
            Reason = NormalizeReason(reason),
            AddedAtUtc = now,
            AddedBy = addedBy,
            ExpiresAtUtc = expiresAtUtc,
        };

        _store.Update(document =>
        {
            document.Entries.RemoveAll(existing => existing.UserId == userId);
            document.Entries.Add(entry.Clone());
            return document;
        });
        await FlushOrThrowAsync();

        _logger.Info(
            "黑名单已写入: UserId={UserId}, ExpiresAt={ExpiresAt}, AddedBy={AddedBy}",
            userId, expiresAtUtc, addedBy);
        return entry.Clone();
    }

    /// <summary>按用户 ID 移除黑名单条目；返回被移除的条目，不存在时返回 <c>null</c>。</summary>
    public async Task<BlacklistEntry?> RemoveAsync(ulong userId)
    {
        if (!_store.Read().Entries.Any(existing => existing.UserId == userId))
        {
            return null;
        }

        BlacklistEntry? removed = null;

        _store.Update(document =>
        {
            var index = document.Entries.FindIndex(existing => existing.UserId == userId);
            if (index >= 0)
            {
                removed = document.Entries[index].Clone();
                document.Entries.RemoveAt(index);
            }

            return document;
        });

        if (removed is null)
        {
            return null;
        }

        await FlushOrThrowAsync();
        _logger.Info("黑名单已移除: UserId={UserId}", userId);
        return removed;
    }

    /// <summary>列出当前有效条目（未过期的按到期时间排序，永久条目排在最后）。</summary>
    public IReadOnlyList<BlacklistEntry> ListActive(DateTimeOffset now)
    {
        return _store.Read().Entries
            .Where(entry => entry.ExpiresAtUtc is null || entry.ExpiresAtUtc > now)
            .OrderBy(entry => entry.ExpiresAtUtc is null ? 1 : 0)
            .ThenBy(entry => entry.ExpiresAtUtc)
            .ThenBy(entry => entry.UserId)
            .Select(entry => entry.Clone())
            .ToList();
    }

    /// <summary>删除所有已过期条目并刷盘，返回删除数量。</summary>
    public async Task<int> RemoveExpiredAsync(DateTimeOffset now)
    {
        if (!_store.Read().Entries.Any(entry => entry.ExpiresAtUtc is { } expiresAt && expiresAt <= now))
        {
            return 0;
        }

        List<BlacklistEntry> removed = [];

        _store.Update(document =>
        {
            removed = document.Entries
                .Where(entry => entry.ExpiresAtUtc is { } expiresAt && expiresAt <= now)
                .Select(entry => entry.Clone())
                .ToList();
            document.Entries.RemoveAll(entry => entry.ExpiresAtUtc is { } expiresAt && expiresAt <= now);
            return document;
        });

        if (removed.Count == 0)
        {
            return 0;
        }

        await FlushOrThrowAsync();
        foreach (var entry in removed)
        {
            _logger.Info(
                "黑名单已到期清理: UserId={UserId}, ExpiredAt={ExpiredAt}",
                entry.UserId, entry.ExpiresAtUtc);
        }

        return removed.Count;
    }

    private async Task FlushOrThrowAsync()
    {
        var failuresBefore = _persistenceMonitor?.FailureCount ?? 0;
        await _store.FlushAsync();

        if (_persistenceMonitor is not null && _persistenceMonitor.FailureCount > failuresBefore)
        {
            throw new IOException("黑名单持久化失败，操作未能可靠落盘");
        }

        _persistenceMonitor?.ReportPersisted();
    }

    internal static string NormalizeReason(string? reason)
    {
        var trimmed = reason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return "未填写原因";
        }

        return trimmed.Length > MaxReasonLength ? trimmed[..MaxReasonLength] : trimmed;
    }
}
