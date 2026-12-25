using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>
/// 违规账本持久化服务与 7 天滑动清零纯函数重算引擎。
/// </summary>
public sealed class ViolationLedgerService : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly DocumentStore<ViolationLedgerDocument> _store;
    private readonly IModerationHealthReporter _healthReporter;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Dictionary<ulong, UserViolationBucket>> _guilds = new();
    private int _nextRecordId = 1;

    public ViolationLedgerService(
        ILogger logger,
        DocumentStore<ViolationLedgerDocument> store)
        : this(logger, store, healthReporter: null)
    {
    }

    internal ViolationLedgerService(
        ILogger logger,
        DocumentStore<ViolationLedgerDocument> store,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Enforcement.ViolationLedgerService");
        _store = store;
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;

        LoadFromStore();
    }

    /// <summary>实时计算某用户在指定时刻的有效违规次数与推荐处罚档位。</summary>
    public UserViolationStatus GetUserStatus(
        ulong guildId,
        ulong userId,
        int cleanResetDays,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var users)
                || !users.TryGetValue(userId, out var bucket))
            {
                return new UserViolationStatus
                {
                    ActiveStreakCount = 0,
                    RecommendedTier = 1,
                    ActiveRecords = [],
                    RecentRecords = [],
                };
            }

            return ComputeStatus(bucket, cleanResetDays, now);
        }
    }

    /// <summary>写入一条已生效的违规记录并立即落盘。</summary>
    public async Task<ViolationRecord> RecordViolationAsync(
        ulong guildId,
        ulong userId,
        int? caseId,
        int effectiveTier,
        ModerationRuleKind primaryRule,
        bool isOpViolation,
        string reason,
        ulong actorId,
        int? timeoutMinutes,
        string? threadActionsSummary,
        DateTimeOffset executedAt)
    {
        ViolationRecord record;

        lock (_gate)
        {
            var bucket = GetOrCreateUserLocked(guildId, userId);
            record = new ViolationRecord
            {
                RecordId = _nextRecordId++,
                CaseId = caseId,
                GuildId = guildId,
                UserId = userId,
                ExecutedAt = executedAt,
                EffectiveTier = effectiveTier,
                PrimaryRule = primaryRule,
                IsOpViolation = isOpViolation,
                Reason = reason,
                ActorId = actorId,
                TimeoutMinutes = timeoutMinutes,
                ThreadActionsSummary = threadActionsSummary,
            };

            bucket.Records.Add(record);
            SaveLocked();
        }

        await _store.FlushAsync();
        _healthReporter.ResolveIncidentIfActive("Storage", "ledger-store", "违规账本持久化已恢复正常");
        _logger.Info(
            "已记入违规账本: GuildId={GuildId}, UserId={UserId}, RecordId={RecordId}, CaseId={CaseId}, Tier={Tier}",
            guildId, userId, record.RecordId, caseId, effectiveTier);
        return record.Clone();
    }

    /// <summary>在断点重试补齐原先失败的禁言或帖子步骤后，同步更新账本记录中的实际生效措施。</summary>
    public async Task UpdateExecutionOutcomeAsync(
        ulong guildId,
        int recordId,
        int? timeoutMinutes,
        string? threadActionsSummary)
    {
        var changed = false;

        lock (_gate)
        {
            if (_guilds.TryGetValue(guildId, out var users))
            {
                foreach (var bucket in users.Values)
                {
                    var match = bucket.Records.FirstOrDefault(r => r.RecordId == recordId);
                    if (match is null)
                    {
                        continue;
                    }

                    if (match.TimeoutMinutes != timeoutMinutes
                        || !string.Equals(match.ThreadActionsSummary, threadActionsSummary, StringComparison.Ordinal))
                    {
                        match.TimeoutMinutes = timeoutMinutes;
                        match.ThreadActionsSummary = threadActionsSummary;
                        SaveLocked();
                        changed = true;
                    }

                    break;
                }
            }
        }

        if (changed)
        {
            await _store.FlushAsync();
            _healthReporter.ResolveIncidentIfActive("Storage", "ledger-store", "违规账本持久化已恢复正常");
        }
    }

    /// <summary>软撤销指定记录（保留审计轨迹，后续有效次数自动重算）。</summary>
    public async Task<(bool Success, string? Error, ViolationRecord? Record)> RevokeRecordAsync(
        ulong guildId,
        int recordId,
        ulong actorId,
        string reason,
        DateTimeOffset now)
    {
        ViolationRecord? target = null;

        lock (_gate)
        {
            if (_guilds.TryGetValue(guildId, out var users))
            {
                foreach (var bucket in users.Values)
                {
                    var match = bucket.Records.FirstOrDefault(r => r.RecordId == recordId);
                    if (match is not null)
                    {
                        target = match;
                        break;
                    }
                }
            }

            if (target is null)
            {
                return (false, $"未找到编号为 {ViolationRecord.FormatId(recordId)} 的违规记录", null);
            }

            if (target.IsRevoked)
            {
                return (false, $"记录 {ViolationRecord.FormatId(recordId)} 已经被撤销", target.Clone());
            }

            target.IsRevoked = true;
            target.RevokedBy = actorId;
            target.RevokedAt = now;
            target.RevokeReason = reason;
            SaveLocked();
            target = target.Clone();
        }

        await _store.FlushAsync();
        _healthReporter.ResolveIncidentIfActive("Storage", "ledger-store", "违规账本持久化已恢复正常");
        _logger.Info(
            "已撤销违规记录: GuildId={GuildId}, RecordId={RecordId}, UserId={UserId}, ActorId={ActorId}",
            guildId, recordId, target.UserId, actorId);
        return (true, null, target);
    }

    /// <summary>手工清零某用户当前活跃违规计数（不硬删历史，仅写入清零时间锚点）。</summary>
    public async Task<UserLedgerReset> ResetUserStreakAsync(
        ulong guildId,
        ulong userId,
        ulong actorId,
        string reason,
        DateTimeOffset now)
    {
        UserLedgerReset reset;

        lock (_gate)
        {
            var bucket = GetOrCreateUserLocked(guildId, userId);
            reset = new UserLedgerReset
            {
                ResetAt = now,
                ActorId = actorId,
                Reason = reason,
            };
            bucket.LastManualReset = reset;
            SaveLocked();
        }

        await _store.FlushAsync();
        _healthReporter.ResolveIncidentIfActive("Storage", "ledger-store", "违规账本持久化已恢复正常");
        _logger.Info(
            "已手工清零用户违规计数: GuildId={GuildId}, UserId={UserId}, ActorId={ActorId}",
            guildId, userId, actorId);
        return reset.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _store.FlushAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "退出时刷新违规账本失败");
            _healthReporter.ReportIncident(
                "Storage",
                IncidentSeverity.Error,
                "违规账本持久化失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "ledger-store");
        }
    }

    private static UserViolationStatus ComputeStatus(
        UserViolationBucket bucket,
        int cleanResetDays,
        DateTimeOffset now)
    {
        var resetSpan = TimeSpan.FromDays(cleanResetDays);

        // 以指定时刻为快照：future 的处罚、撤销和手工清零都不能提前生效。
        var manualResetAsOf = bucket.LastManualReset is { } reset && reset.ResetAt <= now
            ? reset
            : null;
        var manualResetAt = manualResetAsOf?.ResetAt;

        var recordsAsOf = bucket.Records
            .Where(r => r.ExecutedAt <= now)
            .Select(r => CloneAsOf(r, now))
            .ToList();

        var validSorted = recordsAsOf
            .Where(r => !r.IsRevoked && (manualResetAt is null || r.ExecutedAt > manualResetAt.Value))
            .OrderBy(r => r.ExecutedAt)
            .ThenBy(r => r.RecordId)
            .ToList();

        var activeChain = new List<ViolationRecord>();
        foreach (var record in validSorted)
        {
            if (activeChain.Count > 0 && record.ExecutedAt - activeChain[^1].ExecutedAt > resetSpan)
            {
                activeChain.Clear();
            }

            activeChain.Add(record);
        }

        // 若最新一次有效处罚距今已超过 7 天，计数自动清零
        if (activeChain.Count > 0 && now - activeChain[^1].ExecutedAt > resetSpan)
        {
            activeChain.Clear();
        }

        var lastActive = activeChain.Count > 0 ? activeChain[^1] : null;
        var activeCount = activeChain.Count;
        var recent = recordsAsOf
            .OrderByDescending(r => r.ExecutedAt)
            .ThenByDescending(r => r.RecordId)
            .Take(10)
            .ToList();

        return new UserViolationStatus
        {
            ActiveStreakCount = activeCount,
            RecommendedTier = Math.Min(PunishmentTierTable.MaxTier, activeCount + 1),
            LastEffectiveTier = lastActive?.EffectiveTier,
            LastViolationAt = lastActive?.ExecutedAt,
            ResetsAt = lastActive is null ? null : lastActive.ExecutedAt + resetSpan,
            LastManualReset = manualResetAsOf?.Clone(),
            ActiveRecords = activeChain,
            RecentRecords = recent,
        };
    }

    private static ViolationRecord CloneAsOf(ViolationRecord record, DateTimeOffset now)
    {
        var clone = record.Clone();
        if (clone.IsRevoked && clone.RevokedAt is { } revokedAt && revokedAt > now)
        {
            clone.IsRevoked = false;
            clone.RevokedBy = null;
            clone.RevokedAt = null;
            clone.RevokeReason = null;
        }

        return clone;
    }

    private void LoadFromStore()
    {
        var doc = _store.Read();
        var maxRecordId = 0;
        var totalRecords = 0;

        lock (_gate)
        {
            foreach (var guild in doc.Guilds ?? [])
            {
                var users = new Dictionary<ulong, UserViolationBucket>();
                foreach (var user in guild.Users ?? [])
                {
                    users[user.UserId] = user;
                    foreach (var record in user.Records ?? [])
                    {
                        totalRecords++;
                        if (record.RecordId > maxRecordId)
                        {
                            maxRecordId = record.RecordId;
                        }
                    }
                }

                _guilds[guild.GuildId] = users;
            }

            _nextRecordId = Math.Max(doc.NextRecordId, maxRecordId + 1);
        }

        _logger.Info("违规账本已加载: {GuildCount} 个服务器, {RecordCount} 条历史记录, NextRecordId={NextId}",
            _guilds.Count, totalRecords, _nextRecordId);
    }

    private UserViolationBucket GetOrCreateUserLocked(ulong guildId, ulong userId)
    {
        if (!_guilds.TryGetValue(guildId, out var users))
        {
            users = new Dictionary<ulong, UserViolationBucket>();
            _guilds[guildId] = users;
        }

        if (!users.TryGetValue(userId, out var bucket))
        {
            bucket = new UserViolationBucket { UserId = userId };
            users[userId] = bucket;
        }

        return bucket;
    }

    private void SaveLocked()
    {
        try
        {
            var document = new ViolationLedgerDocument
            {
                NextRecordId = _nextRecordId,
                Guilds = _guilds.Select(pair => new GuildViolationBucket
                {
                    GuildId = pair.Key,
                    Users = pair.Value.Values.Select(u => new UserViolationBucket
                    {
                        UserId = u.UserId,
                        LastManualReset = u.LastManualReset?.Clone(),
                        Records = u.Records.Select(r => r.Clone()).ToList(),
                    }).ToList(),
                }).ToList(),
            };

            _store.Set(document);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "序列化违规账本失败");
            _healthReporter.ReportIncident(
                "Storage",
                IncidentSeverity.Error,
                "违规账本持久化失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "ledger-store");
        }
    }
}
