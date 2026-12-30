using System.Collections.Concurrent;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>
/// 持久化风控单据仓库 + 单据级异步互斥锁（防双管理员并发点按钮重入执行）。
/// <para>
/// 活跃单据常驻内存；修改只原子重写单张文件；终态单据超过保留期后移动到归档目录，归档单据按需读取。</para>
/// </summary>
public sealed class ModerationCaseStore : IAsyncDisposable
{
    private const string CaseIdCounterKey = "LastCaseId";

    private readonly ILogger _logger;
    private readonly ILogger _audit;
    private readonly ModerationCaseLocalData _localData;
    private readonly IModerationHealthReporter _healthReporter;
    private readonly KeyValueStore _idStore;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<int, ModerationCase> _cases = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _caseLocks = new();
    private int _lastCaseId;
    private int _disposed;

    public ModerationCaseStore(
        ILogger logger,
        ModerationCaseLocalData localData)
        : this(logger, localData, healthReporter: null)
    {
    }

    internal ModerationCaseStore(
        ILogger logger,
        ModerationCaseLocalData localData,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Enforcement.ModerationCaseStore");
        _audit = logger.ForContext("Audit.ModerationCaseStore");
        _localData = localData;
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
        _idStore = new KeyValueStore(
            cacheNamespace: "CaseId",
            logError: ex =>
            {
                _logger.Error(ex, "风控单据发号器存储失败");
                _healthReporter.ReportIncident(
                    "Storage",
                    IncidentSeverity.Error,
                    "风控单据发号器存储失败",
                    $"{ex.GetType().Name}: {ex.Message}",
                    "case-id-store");
            },
            allowCorruptRebuild: false,
            storageDirectory: localData.RootDirectory);

        LoadFromStore();
    }

    /// <summary>获取单据级异步互斥锁（配合 <c>using</c> 自动释放）。</summary>
    public async Task<IDisposable> AcquireCaseLockAsync(int caseId, CancellationToken cancellationToken = default)
    {
        var gate = _caseLocks.GetOrAdd(caseId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new LockReleaser(gate);
    }

    /// <summary>创建新单据并立即落盘。</summary>
    public async Task<ModerationCase> CreateCaseAsync(Func<int, ModerationCase> factory)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _writeGate.WaitAsync();
        try
        {
            var id = _lastCaseId + 1;
            var created = factory(id);

            // 先持久化发号器：即使随后文件写入失败或进程崩溃，也宁可跳号也不能复用旧号。
            _idStore.Set<int>(CaseIdCounterKey, id);
            await _idStore.FlushAsync();
            _healthReporter.ResolveIncidentIfActive("Storage", "case-id-store", "风控单据发号器存储已恢复正常");
            _lastCaseId = id;

            _localData.Save(created);

            lock (_gate)
            {
                _cases[id] = created;
            }

            return created.Clone();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>查询单据快照（先查活跃内存，再按需读取归档文件）。</summary>
    public ModerationCase? GetCase(int caseId)
    {
        lock (_gate)
        {
            if (_cases.TryGetValue(caseId, out var active))
            {
                return active.Clone();
            }
        }

        return _localData.Load(caseId)?.Clone();
    }

    /// <summary>查找同服同用户当前仍处于 <see cref="ModerationCaseStatus.PendingReview"/> 的待审单。</summary>
    public ModerationCase? FindPendingCase(ulong guildId, ulong userId)
    {
        lock (_gate)
        {
            var match = _cases.Values
                .Where(c => c.GuildId == guildId
                            && c.TargetUserId == userId
                            && c.Status == ModerationCaseStatus.PendingReview)
                .OrderByDescending(c => c.CaseId)
                .FirstOrDefault();

            return match?.Clone();
        }
    }

    /// <summary>列出当前活跃内存中所有处于 <see cref="ModerationCaseStatus.PendingReview"/> 的待审单。</summary>
    public IReadOnlyList<ModerationCase> GetActivePendingCases()
    {
        lock (_gate)
        {
            return _cases.Values
                .Where(c => c.Status == ModerationCaseStatus.PendingReview)
                .OrderBy(c => c.CaseId)
                .Select(c => c.Clone())
                .ToList();
        }
    }

    /// <summary>查找指定时间之后可合并同事件后续触发的单据（锚定首次结案/创建时间，防止合并刷新无限续期）。</summary>
    public IReadOnlyList<ModerationCase> FindRecentMergeableCases(ulong guildId, ulong userId, DateTimeOffset since)
    {
        lock (_gate)
        {
            return _cases.Values
                .Where(c => c.GuildId == guildId
                            && c.TargetUserId == userId
                            && c.Status is ModerationCaseStatus.Executed
                                or ModerationCaseStatus.PartialFailed
                                or ModerationCaseStatus.DismissedByStaff
                            && (c.ClosedAt ?? c.CreatedAt) >= since)
                .OrderByDescending(c => c.CaseId)
                .Select(c => c.Clone())
                .ToList();
        }
    }

    /// <summary>按账本记录 ID 反查当前活跃的风控单据（供 /风控 撤销 刷新原卡片用）。</summary>
    public ModerationCase? FindCaseByLedgerRecordId(ulong guildId, int recordId)
    {
        lock (_gate)
        {
            var match = _cases.Values.FirstOrDefault(c =>
                c.GuildId == guildId
                && c.Execution?.LedgerRecordId == recordId);

            return match?.Clone();
        }
    }

    /// <summary>原子修改单据并落盘，返回修改后的快照。</summary>
    public async Task<ModerationCase?> UpdateCaseAsync(int caseId, Action<ModerationCase> mutate)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _writeGate.WaitAsync();
        try
        {
            ModerationCase? snapshot;
            bool wasActive;

            lock (_gate)
            {
                wasActive = _cases.TryGetValue(caseId, out var active);
                snapshot = active?.Clone();
            }

            if (snapshot is null)
            {
                wasActive = _localData.ExistsActive(caseId);
                snapshot = _localData.Load(caseId);
                if (snapshot is null)
                {
                    return null;
                }
            }

            mutate(snapshot);
            snapshot.LastUpdatedAt = DateTimeOffset.UtcNow;

            if (!IsTerminalStatus(snapshot.Status) && !wasActive)
            {
                // 归档单据被捞回/重新进入处理流程：移回活跃目录并重新纳入内存索引。
                _localData.MoveToActive(caseId);
                wasActive = true;
            }

            _localData.Save(snapshot);

            if (wasActive)
            {
                lock (_gate)
                {
                    _cases[caseId] = snapshot;
                }
            }

            return snapshot.Clone();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>把超过保留期的活跃终态单据移动到归档目录，返回成功归档数量。</summary>
    public async Task<int> ArchiveTerminalCasesAsync(DateTimeOffset now, TimeSpan retention)
    {
        var (archived, _) = await ArchiveTerminalCasesWithStatsAsync(now, retention);
        return archived;
    }

    /// <summary>把超过保留期的活跃终态单据移动到归档目录，返回成功与失败数量。</summary>
    internal async Task<(int Archived, int Failed)> ArchiveTerminalCasesWithStatsAsync(DateTimeOffset now, TimeSpan retention)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _writeGate.WaitAsync();
        try
        {
            var cutoff = now - retention;
            List<ModerationCase> candidates;
            lock (_gate)
            {
                candidates = _cases.Values
                    .Where(c => IsTerminalStatus(c.Status) && c.LastUpdatedAt <= cutoff)
                    .ToList();
            }

            var archived = 0;
            var failed = 0;
            string? firstError = null;
            foreach (var candidate in candidates)
            {
                try
                {
                    // 确保活跃目录中的文件是最新终态，再同盘移动到归档目录。
                    _localData.Save(candidate);
                    _localData.MoveToArchive(candidate.CaseId);
                    lock (_gate)
                    {
                        _cases.Remove(candidate.CaseId);
                    }

                    archived++;
                }
                catch (Exception ex)
                {
                    failed++;
                    firstError ??= $"{ModerationCase.FormatId(candidate.CaseId)} ({ex.GetType().Name}: {ex.Message})";
                    _logger.Error(ex, "归档风控单据失败: Case={Case}", candidate.CaseId);
                }
            }

            if (failed > 0)
            {
                _healthReporter.ReportIncident(
                    "Storage",
                    IncidentSeverity.Warning,
                    "归档风控历史单据部分失败",
                    $"成功 {archived} 单，失败 {failed} 单；首个错误: {firstError}",
                    "case-archive-io");
            }
            else
            {
                _healthReporter.ResolveIncidentIfActive(
                    "Storage",
                    "case-archive-io",
                    "风控历史单据归档已恢复正常");
            }

            return (archived, failed);
        }
        finally
        {
            _writeGate.Release();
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
            await _idStore.FlushAsync();
            await _idStore.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "退出时刷新风控单据发号器失败");
            _healthReporter.ReportIncident(
                "Storage",
                IncidentSeverity.Error,
                "风控单据发号器存储失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "case-id-store");
        }
        finally
        {
            _writeGate.Dispose();
        }
    }

    private static bool IsTerminalStatus(ModerationCaseStatus status) =>
        status is ModerationCaseStatus.Executed
            or ModerationCaseStatus.DismissedByAi
            or ModerationCaseStatus.DismissedByStaff
            or ModerationCaseStatus.Revoked
            or ModerationCaseStatus.Expired;

    private void LoadFromStore()
    {
        var activeCases = _localData.LoadAllActive();
        var maxId = 0;

        foreach (var item in activeCases)
        {
            // 若上次进程在 Executing 中途崩掉，恢复为 PartialFailed，允许管理员通过「重试失败步骤」安全续跑。
            if (item.Status == ModerationCaseStatus.Executing)
            {
                item.Status = ModerationCaseStatus.PartialFailed;
                item.OperationLogs.Add(new CaseOperationLog
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    ActorId = 0,
                    Action = "重启恢复",
                    Detail = "上次执行中断，已置为部分失败，可点击「重试失败步骤」继续完成",
                });

                try
                {
                    _localData.Save(item);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "持久化重启恢复后的单据失败: Case={Case}", item.CaseId);
                    _healthReporter.ReportIncident(
                        "Storage",
                        IncidentSeverity.Warning,
                        "持久化重启恢复后的风控单据失败",
                        $"单据 {ModerationCase.FormatId(item.CaseId)}: {ex.GetType().Name}: {ex.Message}",
                        "case-archive-io");
                }

                _audit.Warning(
                    "单据重启恢复: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, Transition=Executing->PartialFailed",
                    item, item.GuildId, item.TargetUserId);
            }

            lock (_gate)
            {
                _cases[item.CaseId] = item;
            }

            if (item.CaseId > maxId)
            {
                maxId = item.CaseId;
            }
        }

        // 扫描活跃 + 归档最大编号，防止发号器防抖落盘丢最后一次自增导致编号复用。
        var diskMaxId = Math.Max(maxId, _localData.GetMaxCaseId());
        var storedLastId = _idStore.Get<int>(CaseIdCounterKey, 0);
        _lastCaseId = Math.Max(storedLastId, diskMaxId);
        _idStore.Set<int>(CaseIdCounterKey, _lastCaseId);
        _idStore.FlushAsync().GetAwaiter().GetResult();

        _logger.Info("风控单据仓库已加载: 活跃 {Count} 条单据, LastCaseId={LastId}", _cases.Count, _lastCaseId);
    }

    private sealed class LockReleaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
