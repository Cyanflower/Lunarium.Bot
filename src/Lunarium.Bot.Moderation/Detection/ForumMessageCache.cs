using System.Text.Json;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Debounce;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Moderation.Detection;

/// <summary>
/// 24 小时论坛消息双索引滑动缓存 + 幽灵顶帖观察状态管理。
/// <para>
/// 供规则检测引擎与 AI 预审只读工具共享，保证零额外 Discord REST 消耗；
/// 通过 <see cref="DirtyDebouncer"/> 按脏标记防抖周期流式原子落盘，并在优雅停机时强制刷新，
/// 重启不丢失近 24h 上下文与删消息记录。
/// </para>
/// </summary>
public sealed class ForumMessageCache : IAsyncDisposable
{
    internal const string DefaultDirectoryName = "DocumentStore";
    internal const string DefaultFileName = "ModerationMessageWindow.json";
    internal static readonly TimeSpan DefaultPersistInterval = TimeSpan.FromMinutes(3);

    private const int FileBufferSize = 64 * 1024;
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromHours(25);

    private readonly ILogger _logger;
    private readonly string _filePath;
    private readonly IModerationHealthReporter _healthReporter;
    private readonly DirtyDebouncer _persistDebouncer;
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<ulong, GuildCacheState> _guilds = new();
    private int _disposed;

    internal string FilePath => _filePath;

    [ActivatorUtilitiesConstructor]
    public ForumMessageCache(
        ILogger logger,
        string? storageDirectory = null)
        : this(logger, storageDirectory, DefaultFileName, DefaultPersistInterval, pruneOnLoad: true, healthReporter: null)
    {
    }

    internal ForumMessageCache(
        ILogger logger,
        string? storageDirectory,
        string fileName,
        TimeSpan persistInterval,
        bool pruneOnLoad = true,
        IModerationHealthReporter? healthReporter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        _logger = logger.ForContext("Detection.ForumMessageCache");
        _filePath = ResolveFilePath(storageDirectory, fileName);
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
        _persistDebouncer = Debouncer.CreateDirty(
            PersistSnapshotAsync,
            persistInterval,
            new DirtyDebouncer.Options
            {
                OnError = ex =>
                {
                    _logger.Error(ex, "论坛消息滑窗缓存防抖落盘失败");
                    _healthReporter.ReportIncident(
                        "Storage",
                        IncidentSeverity.Warning,
                        "论坛消息滑窗缓存防抖落盘失败",
                        $"{ex.GetType().Name}: {ex.Message}",
                        "message-cache-store");
                },
            });

        LoadFromDisk(pruneOnLoad);
    }

    /// <summary>
    /// 写入一条新消息，并原子处理：
    /// 1) 2 分钟同帖连续拆分发言合并与低信息量回溯撤销；
    /// 2) 若为实质内容，自动取消同帖同作者正在等待的 10 分钟幽灵顶帖观察。
    /// </summary>
    public CachedForumMessage RecordMessage(
        CachedForumMessage message,
        CachedThreadMeta threadMeta,
        RuleThresholds thresholds)
    {
        lock (_gate)
        {
            var guildState = GetOrCreateGuildLocked(message.GuildId);
            UpsertThreadMetaLocked(guildState, threadMeta);

            var threadList = GetOrCreateThreadMessagesLocked(guildState, message.ThreadId);
            var userList = GetOrCreateUserMessagesLocked(guildState, message.AuthorId);

            // 去重保护（防止重连或重复事件）
            if (guildState.MessagesById.ContainsKey(message.MessageId))
            {
                return guildState.MessagesById[message.MessageId].Clone();
            }

            // 1. 回溯检查同帖 2 分钟连续拆分发言（中间无他人发言）
            var burstWindow = TimeSpan.FromMinutes(thresholds.BurstMergeMinutes);
            var burst = CollectTrailingSameAuthorBurstLocked(threadList, message.AuthorId, message.CreatedAt, burstWindow);

            threadList.Add(message);
            userList.Add(message);
            guildState.MessagesById[message.MessageId] = message;

            var burstHasSubstantive = message.HasSubstantiveMedia
                                      || burst.Any(m => m.HasSubstantiveMedia);
            var mergedVisibleChars = burstHasSubstantive
                ? thresholds.MinSubstantiveChars
                : MessageAnalyzer.CountMergedVisibleChars(burst.Select(m => m.Content).Append(message.Content));

            if (burstHasSubstantive || mergedVisibleChars >= thresholds.MinSubstantiveChars)
            {
                foreach (var previous in burst)
                {
                    if (previous.IsLowInformation && !previous.IsLowInfoRevokedByBurst)
                    {
                        previous.IsLowInfoRevokedByBurst = true;
                    }
                }

                if (message.IsLowInformation && !message.IsLowInfoRevokedByBurst)
                {
                    message.IsLowInfoRevokedByBurst = true;
                }
            }

            MarkDirty();
            return message.Clone();
        }
    }

    /// <summary>标记缓存中的消息已删除，返回删除后的消息快照（未命中缓存返回 <c>null</c>）。</summary>
    public CachedForumMessage? MarkDeleted(
        ulong guildId,
        ulong messageId,
        DateTimeOffset deletedAt,
        DeleteActorKind actorKind)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var guildState)
                || !guildState.MessagesById.TryGetValue(messageId, out var message))
            {
                return null;
            }

            message.DeletedAt = deletedAt;
            message.DeleteActorKind = actorKind;
            MarkDirty();
            return message.Clone();
        }
    }

    /// <summary>通过消息 ID 直接查找缓存消息快照（含已删消息）。</summary>
    public CachedForumMessage? GetMessage(ulong guildId, ulong messageId)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var guildState)
                || !guildState.MessagesById.TryGetValue(messageId, out var message))
            {
                return null;
            }

            return message.Clone();
        }
    }

    /// <summary>按全局唯一的 Discord 消息 ID 跨服务器反查缓存消息快照（用于删消息事件未命中线程缓存时定位）。</summary>
    public CachedForumMessage? FindMessageById(ulong messageId)
    {
        lock (_gate)
        {
            foreach (var guildState in _guilds.Values)
            {
                if (guildState.MessagesById.TryGetValue(messageId, out var message))
                {
                    return message.Clone();
                }
            }

            return null;
        }
    }

    /// <summary>获取帖内消息列表（按时间升序）。</summary>
    public IReadOnlyList<CachedForumMessage> GetThreadMessages(
        ulong guildId,
        ulong threadId,
        DateTimeOffset? since = null)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var guildState)
                || !guildState.MessagesByThread.TryGetValue(threadId, out var list))
            {
                return [];
            }

            IEnumerable<CachedForumMessage> query = list;
            if (since is { } cutoff)
            {
                query = query.Where(m => m.CreatedAt >= cutoff);
            }

            return query.Select(m => m.Clone()).ToList();
        }
    }

    /// <summary>为 AI 调查工具取帖子前后文切片（支持围绕指定消息或取最新 N 条；可选 <paramref name="until"/> 用于历史快照回放）。</summary>
    public IReadOnlyList<CachedForumMessage> GetThreadContextAround(
        ulong guildId,
        ulong threadId,
        ulong? aroundMessageId,
        int limit,
        DateTimeOffset? until = null)
    {
        var clamped = Math.Clamp(limit, 1, 50);

        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var guildState)
                || !guildState.MessagesByThread.TryGetValue(threadId, out var rawList)
                || rawList.Count == 0)
            {
                return [];
            }

            var list = until is { } cutoff
                ? rawList.Where(m => m.CreatedAt <= cutoff).ToList()
                : rawList;

            if (list.Count == 0)
            {
                return [];
            }

            if (aroundMessageId is { } targetId)
            {
                var idx = list.FindIndex(m => m.MessageId == targetId);
                if (idx >= 0)
                {
                    var half = clamped / 2;
                    var start = Math.Max(0, idx - half);
                    var end = Math.Min(list.Count, start + clamped);
                    start = Math.Max(0, end - clamped);
                    return list.GetRange(start, end - start).Select(m => CloneAtCutoff(m, until)).ToList();
                }
            }

            var tailStart = Math.Max(0, list.Count - clamped);
            return list.GetRange(tailStart, list.Count - tailStart).Select(m => CloneAtCutoff(m, until)).ToList();
        }
    }

    /// <summary>为规则引擎与 AI 工具查询用户在指定时间窗内的全部消息（按时间升序，最多取最新 limit 条；可选 <paramref name="until"/> 用于历史快照回放）。</summary>
    public IReadOnlyList<CachedForumMessage> GetUserRecentMessages(
        ulong guildId,
        ulong userId,
        DateTimeOffset since,
        ulong? threadId = null,
        int limit = 200,
        DateTimeOffset? until = null)
    {
        var clamped = Math.Clamp(limit, 1, 500);

        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var guildState)
                || !guildState.MessagesByUser.TryGetValue(userId, out var list))
            {
                return [];
            }

            var filtered = list
                .Where(m => m.CreatedAt >= since
                            && (until is null || m.CreatedAt <= until.Value)
                            && (threadId is null || m.ThreadId == threadId.Value))
                .ToList();

            var start = Math.Max(0, filtered.Count - clamped);
            return filtered.GetRange(start, filtered.Count - start).Select(m => CloneAtCutoff(m, until)).ToList();
        }
    }

    private static CachedForumMessage CloneAtCutoff(CachedForumMessage message, DateTimeOffset? until)
    {
        var clone = message.Clone();
        if (until is { } cutoff && clone.DeletedAt is { } delAt && delAt > cutoff)
        {
            clone.DeletedAt = null;
            clone.DeleteActorKind = DeleteActorKind.Unknown;
        }

        return clone;
    }

    /// <summary>读取帖子元数据快照。</summary>
    public CachedThreadMeta? GetThreadMeta(ulong guildId, ulong threadId)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var guildState)
                || !guildState.Threads.TryGetValue(threadId, out var meta))
            {
                return null;
            }

            return meta.Clone();
        }
    }

    /// <summary>通过 REST 补齐后更新帖子 OP ID。</summary>
    public void UpdateThreadOwner(ulong guildId, ulong threadId, ulong ownerId)
    {
        if (ownerId == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_guilds.TryGetValue(guildId, out var guildState)
                && guildState.Threads.TryGetValue(threadId, out var meta)
                && meta.OwnerId != ownerId)
            {
                meta.OwnerId = ownerId;
                meta.UpdatedAt = DateTimeOffset.UtcNow;
                MarkDirty();
            }
        }
    }

    /// <summary>剪枝超过保留窗口的历史数据。</summary>
    public int Prune(DateTimeOffset now)
    {
        var cutoff = now - RetentionWindow;
        var removedCount = 0;

        lock (_gate)
        {
            foreach (var guildState in _guilds.Values)
            {
                foreach (var (threadId, list) in guildState.MessagesByThread.ToList())
                {
                    var before = list.Count;
                    list.RemoveAll(m => m.CreatedAt < cutoff);
                    removedCount += before - list.Count;

                    if (list.Count == 0)
                    {
                        guildState.MessagesByThread.Remove(threadId);
                    }
                }

                foreach (var (userId, list) in guildState.MessagesByUser.ToList())
                {
                    list.RemoveAll(m => m.CreatedAt < cutoff);
                    if (list.Count == 0)
                    {
                        guildState.MessagesByUser.Remove(userId);
                    }
                }

                foreach (var (messageId, msg) in guildState.MessagesById.ToList())
                {
                    if (msg.CreatedAt < cutoff)
                    {
                        guildState.MessagesById.Remove(messageId);
                    }
                }

                foreach (var (threadId, meta) in guildState.Threads.ToList())
                {
                    if (meta.UpdatedAt < cutoff && !guildState.MessagesByThread.ContainsKey(threadId))
                    {
                        guildState.Threads.Remove(threadId);
                    }
                }
            }

            if (removedCount > 0)
            {
                MarkDirty();
            }
        }

        return removedCount;
    }

    /// <summary>若有变更（或指定强制）则立即将当前 24h 滑动窗口快照落盘。</summary>
    public async Task SaveAndFlushAsync(bool force = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (force || _persistDebouncer.IsDirty)
        {
            await _persistDebouncer.ExecuteNowAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            Prune(DateTimeOffset.UtcNow);
            await _persistDebouncer.ExecuteNowAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "退出时刷新论坛消息缓存失败");
            _healthReporter.ReportIncident(
                "Storage",
                IncidentSeverity.Warning,
                "退出时刷新论坛消息缓存失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "message-cache-store");
        }
        finally
        {
            await _persistDebouncer.DisposeAsync();
            _persistGate.Dispose();
        }
    }

    private static string ResolveFilePath(string? storageDirectory, string fileName) =>
        string.IsNullOrWhiteSpace(storageDirectory)
            ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, DefaultDirectoryName, fileName))
            : Path.GetFullPath(Path.Combine(storageDirectory, fileName));

    private void LoadFromDisk(bool pruneOnLoad)
    {
        MessageWindowDocument? doc = null;

        if (File.Exists(_filePath) && new FileInfo(_filePath).Length > 0)
        {
            try
            {
                using var stream = new FileStream(
                    _filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    FileBufferSize,
                    useAsync: false);
                doc = JsonSerializer.Deserialize(stream, ModerationJsonContext.Relaxed.MessageWindowDocument);
            }
            catch (JsonException ex)
            {
                var archivePath = TryArchiveCorruptFile(_filePath);
                _logger.Error(ex, "论坛消息滑窗缓存文件损坏，已归档重建: Path={Path}, Archive={Archive}", _filePath, archivePath ?? "(none)");
                _healthReporter.ReportIncident(
                    "Storage",
                    IncidentSeverity.Warning,
                    "论坛消息滑窗缓存文件损坏已重建",
                    $"{ex.GetType().Name}: {ex.Message}",
                    "message-cache-store");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.Error(ex, "读取论坛消息滑窗缓存文件失败，将从空缓存启动: Path={Path}", _filePath);
                _healthReporter.ReportIncident(
                    "Storage",
                    IncidentSeverity.Warning,
                    "读取论坛消息滑窗缓存文件失败",
                    $"{ex.GetType().Name}: {ex.Message}",
                    "message-cache-store");
            }
        }

        var loadedMessages = 0;

        if (doc is not null)
        {
            lock (_gate)
            {
                foreach (var bucket in doc.Guilds ?? [])
                {
                    var state = GetOrCreateGuildLocked(bucket.GuildId);

                    foreach (var meta in bucket.Threads ?? [])
                    {
                        state.Threads[meta.ThreadId] = meta;
                    }

                    foreach (var msg in (bucket.Messages ?? []).OrderBy(m => m.CreatedAt).ThenBy(m => m.MessageId))
                    {
                        if (state.MessagesById.TryAdd(msg.MessageId, msg))
                        {
                            GetOrCreateThreadMessagesLocked(state, msg.ThreadId).Add(msg);
                            GetOrCreateUserMessagesLocked(state, msg.AuthorId).Add(msg);
                            loadedMessages++;
                        }
                    }
                }
            }
        }

        if (pruneOnLoad)
        {
            Prune(DateTimeOffset.UtcNow);
        }

        _logger.Info(
            "论坛消息滑窗缓存已加载: {GuildCount} 个服务器, {MessageCount} 条消息",
            _guilds.Count, loadedMessages);
    }

    private void MarkDirty()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _persistDebouncer.MarkDirty();
        }
        catch (ObjectDisposedException)
        {
            // 停机收尾阶段忽略并发晚到的脏标记
        }
    }

    private async Task PersistSnapshotAsync(CancellationToken cancellationToken)
    {
        await _persistGate.WaitAsync(cancellationToken);
        try
        {
            MessageWindowDocument document;
            lock (_gate)
            {
                document = BuildDocumentLocked();
            }

            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = _filePath + ".tmp";
            try
            {
                await using (var stream = new FileStream(
                    tempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    FileBufferSize,
                    useAsync: true))
                {
                    await JsonSerializer.SerializeAsync(
                        stream,
                        document,
                        ModerationJsonContext.Relaxed.MessageWindowDocument,
                        cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }

                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }

            _healthReporter.ResolveIncidentIfActive(
                "Storage",
                "message-cache-store",
                "论坛消息滑窗缓存持久化已恢复正常");
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private MessageWindowDocument BuildDocumentLocked()
    {
        var guilds = new List<MessageWindowGuildBucket>(_guilds.Count);
        foreach (var pair in _guilds)
        {
            var threads = new List<CachedThreadMeta>(pair.Value.Threads.Count);
            foreach (var meta in pair.Value.Threads.Values)
            {
                threads.Add(meta.Clone());
            }

            var messages = new List<CachedForumMessage>(pair.Value.MessagesById.Count);
            foreach (var msg in pair.Value.MessagesById.Values)
            {
                messages.Add(msg.Clone());
            }

            messages.Sort(static (a, b) =>
            {
                var cmp = a.CreatedAt.CompareTo(b.CreatedAt);
                return cmp != 0 ? cmp : a.MessageId.CompareTo(b.MessageId);
            });

            guilds.Add(new MessageWindowGuildBucket
            {
                GuildId = pair.Key,
                Threads = threads,
                Messages = messages,
            });
        }

        return new MessageWindowDocument { Guilds = guilds };
    }

    private string? TryArchiveCorruptFile(string path)
    {
        try
        {
            var archivePath = $"{path}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            File.Move(path, archivePath, overwrite: true);
            return archivePath;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "归档损坏的论坛消息滑窗缓存文件失败: Path={Path}", path);
            return null;
        }
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warning(ex, "清理论坛消息滑窗缓存临时文件失败: Path={Path}", path);
        }
    }

    private GuildCacheState GetOrCreateGuildLocked(ulong guildId)
    {
        if (!_guilds.TryGetValue(guildId, out var state))
        {
            state = new GuildCacheState();
            _guilds[guildId] = state;
        }

        return state;
    }

    private static void UpsertThreadMetaLocked(GuildCacheState state, CachedThreadMeta incoming)
    {
        if (state.Threads.TryGetValue(incoming.ThreadId, out var existing))
        {
            if (!string.IsNullOrWhiteSpace(incoming.ForumName))
            {
                existing.ForumName = incoming.ForumName;
            }

            if (!string.IsNullOrWhiteSpace(incoming.Title))
            {
                existing.Title = incoming.Title;
            }

            if (incoming.OwnerId != 0)
            {
                existing.OwnerId = incoming.OwnerId;
            }

            if (incoming.CategoryId != 0)
            {
                existing.CategoryId = incoming.CategoryId;
            }

            existing.UpdatedAt = incoming.UpdatedAt;
        }
        else
        {
            state.Threads[incoming.ThreadId] = incoming.Clone();
        }

        // 同一论坛分区内的旧缓存帖子共享大分区 ID；任一帖收到新消息时顺带补齐，便于旧数据平滑过渡。
        if (incoming.CategoryId != 0)
        {
            foreach (var meta in state.Threads.Values)
            {
                if (meta.ForumChannelId == incoming.ForumChannelId && meta.CategoryId != incoming.CategoryId)
                {
                    meta.CategoryId = incoming.CategoryId;
                }
            }
        }
    }

    private static List<CachedForumMessage> GetOrCreateThreadMessagesLocked(GuildCacheState state, ulong threadId)
    {
        if (!state.MessagesByThread.TryGetValue(threadId, out var list))
        {
            list = [];
            state.MessagesByThread[threadId] = list;
        }

        return list;
    }

    private static List<CachedForumMessage> GetOrCreateUserMessagesLocked(GuildCacheState state, ulong userId)
    {
        if (!state.MessagesByUser.TryGetValue(userId, out var list))
        {
            list = [];
            state.MessagesByUser[userId] = list;
        }

        return list;
    }

    private static List<CachedForumMessage> CollectTrailingSameAuthorBurstLocked(
        List<CachedForumMessage> threadList,
        ulong authorId,
        DateTimeOffset currentTime,
        TimeSpan mergeWindow)
    {
        // 收集末尾连续的同作者消息（按时间正序），再按“burst 首条锚定”分组，避免高频连发无限串联
        var trailing = new List<CachedForumMessage>();
        for (var i = threadList.Count - 1; i >= 0; i--)
        {
            var prev = threadList[i];
            if (prev.AuthorId != authorId)
            {
                break;
            }

            trailing.Add(prev);
        }

        if (trailing.Count == 0)
        {
            return [];
        }

        trailing.Reverse();

        var burstStart = trailing[0].CreatedAt;
        var burstStartIndex = 0;
        for (var i = 1; i < trailing.Count; i++)
        {
            if (trailing[i].CreatedAt - burstStart > mergeWindow)
            {
                burstStart = trailing[i].CreatedAt;
                burstStartIndex = i;
            }
        }

        // 当前消息已超出最后一个 burst 的 2 分钟锚定窗口，则另起新 burst
        if (currentTime - burstStart > mergeWindow)
        {
            return [];
        }

        return trailing.GetRange(burstStartIndex, trailing.Count - burstStartIndex);
    }

    private sealed class GuildCacheState
    {
        public Dictionary<ulong, CachedThreadMeta> Threads { get; } = new();
        public Dictionary<ulong, List<CachedForumMessage>> MessagesByThread { get; } = new();
        public Dictionary<ulong, List<CachedForumMessage>> MessagesByUser { get; } = new();
        public Dictionary<ulong, CachedForumMessage> MessagesById { get; } = new();
    }
}
