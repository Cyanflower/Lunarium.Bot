using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Proto.Health;
using Lunarium.Common.Storage;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Enforcement;

/// <summary>
/// 疑似脚本处罚独立档案服务（<c>DocumentStore/ModerationScriptPenalties.json</c>）。
/// <para>
/// 记录永久留存（不随常规 7 天滑窗清零），仅在管理员正式审批执行后写入，
/// 并支持在 <c>/风控 撤销</c> 撤销关联账本记录时联动软撤销。
/// </para>
/// </summary>
public sealed class ScriptPenaltyService : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly DocumentStore<ScriptPenaltyDocument> _store;
    private readonly IModerationHealthReporter _healthReporter;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Dictionary<ulong, UserScriptPenaltyBucket>> _guilds = new();
    private int _nextRecordId = 1;

    public ScriptPenaltyService(
        ILogger logger,
        DocumentStore<ScriptPenaltyDocument> store)
        : this(logger, store, healthReporter: null)
    {
    }

    internal ScriptPenaltyService(
        ILogger logger,
        DocumentStore<ScriptPenaltyDocument> store,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Enforcement.ScriptPenaltyService");
        _store = store;
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;

        LoadFromStore();
    }

    /// <summary>查询某用户的永久脚本处罚档案状态（可传入历史快照时间）。</summary>
    public ScriptPenaltyStatus GetUserStatus(
        ulong guildId,
        ulong userId,
        DateTimeOffset? asOf = null)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out var users)
                || !users.TryGetValue(userId, out var bucket))
            {
                return EmptyStatus();
            }

            var records = bucket.Records
                .Where(r => asOf is null || r.ExecutedAt <= asOf.Value)
                .Select(r => CloneAsOf(r, asOf))
                .ToList();

            var active = records
                .Where(r => !r.IsRevoked)
                .OrderBy(r => r.ExecutedAt)
                .ThenBy(r => r.RecordId)
                .ToList();

            var recent = records
                .OrderByDescending(r => r.ExecutedAt)
                .ThenByDescending(r => r.RecordId)
                .Take(10)
                .ToList();

            var last = active.Count > 0 ? active[^1] : null;
            return new ScriptPenaltyStatus
            {
                ActiveRecordCount = active.Count,
                MaxEffectiveTier = active.Count > 0 ? active.Max(r => r.AppliedTier) : 0,
                LastEffectiveTier = last?.AppliedTier,
                LastPenaltyAt = last?.ExecutedAt,
                ActiveRecords = active,
                RecentRecords = recent,
            };
        }
    }

    public static ScriptPenaltyStatus EmptyStatus() => new()
    {
        ActiveRecordCount = 0,
        MaxEffectiveTier = 0,
        ActiveRecords = [],
        RecentRecords = [],
    };

    /// <summary>写入一条已生效的脚本处罚记录并立即落盘。</summary>
    public async Task<ScriptPenaltyRecord> RecordPenaltyAsync(
        ulong guildId,
        ulong userId,
        int? caseId,
        int? ledgerRecordId,
        int appliedTier,
        ModerationRuleKind primaryRule,
        string reason,
        ulong actorId,
        DateTimeOffset executedAt)
    {
        ScriptPenaltyRecord record;

        lock (_gate)
        {
            var bucket = GetOrCreateUserLocked(guildId, userId);
            record = new ScriptPenaltyRecord
            {
                RecordId = _nextRecordId++,
                CaseId = caseId,
                LedgerRecordId = ledgerRecordId,
                GuildId = guildId,
                UserId = userId,
                ExecutedAt = executedAt,
                AppliedTier = appliedTier,
                PrimaryRule = primaryRule,
                Reason = reason,
                ActorId = actorId,
            };

            bucket.Records.Add(record);
            SaveLocked();
        }

        await _store.FlushAsync();
        _healthReporter.ResolveIncidentIfActive("Storage", "script-penalty-store", "脚本处罚档案持久化已恢复正常");
        _logger.Info(
            "已记入脚本处罚档案: GuildId={GuildId}, UserId={UserId}, ScriptRecordId={ScriptRecordId}, LedgerRecordId={LedgerRecordId}, CaseId={CaseId}, Tier={Tier}",
            guildId, userId, ScriptPenaltyRecord.FormatId(record.RecordId), ledgerRecordId, caseId, appliedTier);
        return record.Clone();
    }

    /// <summary>按关联的常规违规账本编号联动软撤销脚本处罚记录。</summary>
    public async Task<(bool Found, ScriptPenaltyRecord? Record)> RevokeByLedgerRecordIdAsync(
        ulong guildId,
        int ledgerRecordId,
        ulong actorId,
        string reason,
        DateTimeOffset now)
    {
        ScriptPenaltyRecord? target = null;
        var changed = false;

        lock (_gate)
        {
            if (_guilds.TryGetValue(guildId, out var users))
            {
                foreach (var bucket in users.Values)
                {
                    var match = bucket.Records.FirstOrDefault(r => r.LedgerRecordId == ledgerRecordId);
                    if (match is null)
                    {
                        continue;
                    }

                    target = match;
                    if (!match.IsRevoked)
                    {
                        match.IsRevoked = true;
                        match.RevokedBy = actorId;
                        match.RevokedAt = now;
                        match.RevokeReason = reason;
                        SaveLocked();
                        changed = true;
                    }

                    target = match.Clone();
                    break;
                }
            }
        }

        if (changed)
        {
            await _store.FlushAsync();
            _healthReporter.ResolveIncidentIfActive("Storage", "script-penalty-store", "脚本处罚档案持久化已恢复正常");
            _logger.Info(
                "已联动撤销脚本处罚记录: GuildId={GuildId}, ScriptRecordId={ScriptRecordId}, LedgerRecordId={LedgerRecordId}, ActorId={ActorId}",
                guildId, ScriptPenaltyRecord.FormatId(target!.RecordId), ledgerRecordId, actorId);
        }

        return (target is not null, target);
    }

    /// <summary>按脚本处罚编号软撤销记录。</summary>
    public async Task<(bool Found, ScriptPenaltyRecord? Record)> RevokeByRecordIdAsync(
        ulong guildId,
        int scriptRecordId,
        ulong actorId,
        string reason,
        DateTimeOffset now)
    {
        ScriptPenaltyRecord? target = null;
        var changed = false;

        lock (_gate)
        {
            if (_guilds.TryGetValue(guildId, out var users))
            {
                foreach (var bucket in users.Values)
                {
                    var match = bucket.Records.FirstOrDefault(r => r.RecordId == scriptRecordId);
                    if (match is null)
                    {
                        continue;
                    }

                    target = match;
                    if (!match.IsRevoked)
                    {
                        match.IsRevoked = true;
                        match.RevokedBy = actorId;
                        match.RevokedAt = now;
                        match.RevokeReason = reason;
                        SaveLocked();
                        changed = true;
                    }

                    target = match.Clone();
                    break;
                }
            }
        }

        if (changed)
        {
            await _store.FlushAsync();
            _healthReporter.ResolveIncidentIfActive("Storage", "script-penalty-store", "脚本处罚档案持久化已恢复正常");
            _logger.Info(
                "已撤销脚本处罚记录: GuildId={GuildId}, ScriptRecordId={ScriptRecordId}, ActorId={ActorId}",
                guildId, ScriptPenaltyRecord.FormatId(target!.RecordId), actorId);
        }

        return (target is not null, target);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _store.FlushAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "退出时刷新脚本处罚档案失败");
            _healthReporter.ReportIncident(
                "Storage",
                IncidentSeverity.Error,
                "脚本处罚档案持久化失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "script-penalty-store");
        }
    }

    private static ScriptPenaltyRecord CloneAsOf(ScriptPenaltyRecord record, DateTimeOffset? asOf)
    {
        var clone = record.Clone();
        if (asOf is { } cutoff && clone.IsRevoked && clone.RevokedAt is { } revokedAt && revokedAt > cutoff)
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
                var users = new Dictionary<ulong, UserScriptPenaltyBucket>();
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

        _logger.Info("脚本处罚档案已加载: {GuildCount} 个服务器, {RecordCount} 条历史记录, NextRecordId={NextId}",
            _guilds.Count, totalRecords, _nextRecordId);
    }

    private UserScriptPenaltyBucket GetOrCreateUserLocked(ulong guildId, ulong userId)
    {
        if (!_guilds.TryGetValue(guildId, out var users))
        {
            users = new Dictionary<ulong, UserScriptPenaltyBucket>();
            _guilds[guildId] = users;
        }

        if (!users.TryGetValue(userId, out var bucket))
        {
            bucket = new UserScriptPenaltyBucket { UserId = userId };
            users[userId] = bucket;
        }

        return bucket;
    }

    private void SaveLocked()
    {
        try
        {
            var document = new ScriptPenaltyDocument
            {
                NextRecordId = _nextRecordId,
                Guilds = _guilds.Select(pair => new GuildScriptPenaltyBucket
                {
                    GuildId = pair.Key,
                    Users = pair.Value.Values.Select(u => new UserScriptPenaltyBucket
                    {
                        UserId = u.UserId,
                        Records = u.Records.Select(r => r.Clone()).ToList(),
                    }).ToList(),
                }).ToList(),
            };

            _store.Set(document);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "序列化脚本处罚档案失败");
            _healthReporter.ReportIncident(
                "Storage",
                IncidentSeverity.Error,
                "脚本处罚档案持久化失败",
                $"{ex.GetType().Name}: {ex.Message}",
                "script-penalty-store");
        }
    }
}
