using System.Collections.Concurrent;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>
/// 持久化风控单据仓库 + 单据级异步互斥锁（防双管理员并发点按钮重入执行）。
/// </summary>
public sealed class ModerationCaseStore : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly ILogger _audit;
    private readonly DocumentStore<ModerationCaseDocument> _store;
    private readonly object _gate = new();
    private readonly Dictionary<int, ModerationCase> _cases = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _caseLocks = new();
    private int _nextCaseId = 1;

    public ModerationCaseStore(
        ILogger logger,
        DocumentStore<ModerationCaseDocument> store)
    {
        _logger = logger.ForContext("Enforcement.ModerationCaseStore");
        _audit = logger.ForContext("Audit.ModerationCaseStore");
        _store = store;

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
        ModerationCase created;

        lock (_gate)
        {
            var id = _nextCaseId++;
            created = factory(id);
            _cases[id] = created;
            SaveLocked();
            created = created.Clone();
        }

        await _store.FlushAsync();
        return created;
    }

    /// <summary>查询单据快照。</summary>
    public ModerationCase? GetCase(int caseId)
    {
        lock (_gate)
        {
            return _cases.TryGetValue(caseId, out var existing) ? existing.Clone() : null;
        }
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

    /// <summary>按账本记录 ID 反查关联的风控单据（供 /风控 撤销 刷新原卡片用）。</summary>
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
        ModerationCase? snapshot;

        lock (_gate)
        {
            if (!_cases.TryGetValue(caseId, out var existing))
            {
                return null;
            }

            mutate(existing);
            existing.LastUpdatedAt = DateTimeOffset.UtcNow;
            SaveLocked();
            snapshot = existing.Clone();
        }

        await _store.FlushAsync();
        return snapshot;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _store.FlushAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "退出时刷新风控单据仓库失败");
        }
    }

    private void LoadFromStore()
    {
        var doc = _store.Read();
        var maxId = 0;

        lock (_gate)
        {
            foreach (var item in doc.Cases ?? [])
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
                    _audit.Warning(
                        "单据重启恢复: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, Transition=Executing->PartialFailed",
                        item, item.GuildId, item.TargetUserId);
                }

                _cases[item.CaseId] = item;
                if (item.CaseId > maxId)
                {
                    maxId = item.CaseId;
                }
            }

            _nextCaseId = Math.Max(doc.NextCaseId, maxId + 1);
        }

        _logger.Info("风控单据仓库已加载: {Count} 条单据, NextCaseId={NextId}", _cases.Count, _nextCaseId);
    }

    private void SaveLocked()
    {
        try
        {
            var document = new ModerationCaseDocument
            {
                NextCaseId = _nextCaseId,
                Cases = _cases.Values
                    .OrderBy(c => c.CaseId)
                    .Select(c => c.Clone())
                    .ToList(),
            };

            _store.Set(document);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "序列化风控单据仓库失败");
        }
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
