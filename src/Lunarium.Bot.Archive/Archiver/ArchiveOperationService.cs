using System.Net;

using Discord;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;

using Lunarium.Bot.Archive.Health;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Archive.Notifier;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

using Polly.Retry;

namespace Lunarium.Bot.Archive.Archiver;

/// <summary>归档操作失败的分类，供斜杠命令选择对应的提示样式。</summary>
public enum ArchiveOperationErrorKind
{
    None,
    InvalidInput,
    NotFound,
    GuildMismatch,
    Forbidden,
    PinnedProtected,
    PendingAlertConflict,
    Internal,
}

/// <summary><see cref="ArchiveOperationService.AddPriorityAsync"/> 的结果。</summary>
public readonly record struct ArchivePriorityAddResult(
    HttpStatusCode StatusCode,
    string? Message,
    bool IsUpdated,
    PriorityArchiveEntry? EffectiveEntry,
    bool WasAlreadyArchived,
    bool AuditCardSent,
    ArchiveOperationErrorKind ErrorKind = ArchiveOperationErrorKind.None);

/// <summary><see cref="ArchiveOperationService.RemovePriorityAsync"/> 的结果。</summary>
public readonly record struct ArchivePriorityRemoveResult(
    HttpStatusCode StatusCode,
    string? Message,
    PriorityArchiveEntry? RemovedEntry,
    bool AuditCardSent,
    ArchiveOperationErrorKind ErrorKind = ArchiveOperationErrorKind.None);

/// <summary><see cref="ArchiveOperationService.LockThreadAsync"/> 的结果。</summary>
public readonly record struct ArchiveThreadLockResult(
    HttpStatusCode StatusCode,
    string? Message,
    bool IsUpdated,
    ThreadLockEntry? EffectiveEntry,
    bool AuditCardSent,
    ArchiveOperationErrorKind ErrorKind = ArchiveOperationErrorKind.None);

/// <summary><see cref="ArchiveOperationService.UnlockThreadAsync"/> 的结果。</summary>
public readonly record struct ArchiveThreadUnlockResult(
    HttpStatusCode StatusCode,
    string? Message,
    bool WasLocked,
    ThreadLockEntry? RemovedLocalEntry,
    bool CleanedLocalRecord,
    bool AuditCardSent,
    ArchiveOperationErrorKind ErrorKind = ArchiveOperationErrorKind.None);

/// <summary>
/// 归档 / 锁帖的核心业务协调层。
/// <para>
/// 斜杠命令、内部 HTTP RPC 与定时任务共用同一套校验、Discord 写入顺序与审计卡片逻辑，
/// 避免同一种操作在不同入口出现行为差异。
/// </para>
/// </summary>
public sealed class ArchiveOperationService : IArchiveOperations
{
    /// <summary>原因的最大长度。</summary>
    public const int MaxReasonLength = 200;

    /// <summary>自动解锁连续失败多少次后放弃。</summary>
    private const int MaxUnlockAttempts = 3;

    /// <summary>自动解锁失败后的重试间隔。</summary>
    private static readonly TimeSpan UnlockRetryDelay = TimeSpan.FromMinutes(10);

    /// <summary>到期时间距离现在的最大窗口。</summary>
    private static readonly TimeSpan MaxExpirationWindow = TimeSpan.FromDays(3650);

    private readonly ILogger _logger;
    private readonly ConfigLoader<ArchiveConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly NotifierManager _notifier;
    private readonly PinnedMonitoring _pinnedMonitoring;
    private readonly PriorityArchiveService _priorityArchive;
    private readonly ThreadLockService _threadLock;
    private readonly IArchiveHealthReporter _healthReporter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;

    internal ArchiveOperationService(
        ILogger logger,
        ConfigLoader<ArchiveConfig> configLoader,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimitedExecutor,
        NotifierManager notifier,
        PinnedMonitoring pinnedMonitoring,
        PriorityArchiveService priorityArchive,
        ThreadLockService threadLock,
        IArchiveHealthReporter? healthReporter = null)
    {
        _logger = logger.ForContext("ArchiveOperation");
        _configLoader = configLoader;
        _client = client;
        _rateLimitedExecutor = rateLimitedExecutor;
        _notifier = notifier;
        _pinnedMonitoring = pinnedMonitoring;
        _priorityArchive = priorityArchive;
        _threadLock = threadLock;
        _healthReporter = healthReporter ?? NullArchiveHealthReporter.Instance;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    #region 优先归档

    /// <summary>添加或更新优先归档记录；可选先立即归档目标帖子。</summary>
    public async Task<ArchivePriorityAddResult> AddPriorityAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        string reason,
        DateTimeOffset? expireAt,
        bool archiveImmediately,
        bool onlyExtendExpiration,
        CancellationToken cancellationToken)
    {
        if (guildId == 0)
        {
            return FailPriorityAdd(HttpStatusCode.BadRequest, "服务器 ID 无效", ArchiveOperationErrorKind.InvalidInput);
        }

        if (threadId == 0)
        {
            return FailPriorityAdd(HttpStatusCode.BadRequest, "帖子 ID 无效", ArchiveOperationErrorKind.InvalidInput);
        }

        var now = DateTimeOffset.UtcNow;

        if (!TryNormalizeReason(reason, out var normalizedReason, out var reasonError))
        {
            return FailPriorityAdd(HttpStatusCode.BadRequest, reasonError, ArchiveOperationErrorKind.InvalidInput);
        }

        if (!TryValidateExpireAt(now, expireAt, out var expireError))
        {
            return FailPriorityAdd(HttpStatusCode.BadRequest, expireError, ArchiveOperationErrorKind.InvalidInput);
        }

        if (!IsGuildConfigured(guildId))
        {
            return FailPriorityAdd(HttpStatusCode.NotFound, "当前服务器尚未配置归档", ArchiveOperationErrorKind.NotFound);
        }

        var lookup = await GetThreadAsync(guildId, threadId, cancellationToken);
        if (lookup.Thread is not { } thread)
        {
            return FailPriorityAdd(lookup.StatusCode, lookup.Message, lookup.ErrorKind);
        }

        var protection = CheckPinnedProtection(guildId, thread);
        if (protection is { } conflict)
        {
            return FailPriorityAdd(conflict.StatusCode, conflict.Message, conflict.ErrorKind);
        }

        var wasAlreadyArchived = thread.IsArchived;

        if (archiveImmediately && !thread.IsArchived)
        {
            var modify = await TryModifyAsync(
                thread,
                properties => properties.Archived = true,
                cancellationToken);

            if (!modify.Success)
            {
                return FailPriorityAdd(modify.StatusCode, modify.Message, modify.ErrorKind);
            }
        }

        var entry = new PriorityArchiveEntry
        {
            ThreadId = thread.Id,
            AuthorId = thread.OwnerId,
            AddedBy = operatorId,
            AddedAt = now,
            Reason = normalizedReason,
            ExpireAt = expireAt,
        };

        var upsert = await _priorityArchive.AddOrUpdateAsync(
            guildId,
            entry,
            cancellationToken,
            onlyExtendExpiration);

        var auditCardSent = await SendAuditCardAsync(
            NotifierComponent.PriorityArchiveAdded(guildId, upsert.EffectiveEntry, upsert.IsUpdated),
            guildId,
            cancellationToken);

        _logger.Info(
            "优先归档已保存: GuildId={GuildId}, ThreadId={ThreadId}, OperatorId={OperatorId}, Updated={Updated}, ExpireAt={ExpireAt}",
            guildId, thread.Id, operatorId, upsert.IsUpdated, upsert.EffectiveEntry.ExpireAt);

        return new ArchivePriorityAddResult(
            HttpStatusCode.OK,
            null,
            upsert.IsUpdated,
            upsert.EffectiveEntry,
            wasAlreadyArchived,
            auditCardSent);
    }

    /// <summary>移除优先归档记录（不解除帖子当前的归档状态）。</summary>
    public async Task<ArchivePriorityRemoveResult> RemovePriorityAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        CancellationToken cancellationToken)
    {
        if (guildId == 0)
        {
            return new ArchivePriorityRemoveResult(
                HttpStatusCode.BadRequest,
                "服务器 ID 无效",
                null,
                false,
                ArchiveOperationErrorKind.InvalidInput);
        }

        if (threadId == 0)
        {
            return new ArchivePriorityRemoveResult(
                HttpStatusCode.BadRequest,
                "帖子 ID 无效",
                null,
                false,
                ArchiveOperationErrorKind.InvalidInput);
        }

        if (!IsGuildConfigured(guildId))
        {
            return new ArchivePriorityRemoveResult(
                HttpStatusCode.NotFound,
                "当前服务器尚未配置归档",
                null,
                false,
                ArchiveOperationErrorKind.NotFound);
        }

        var remove = await _priorityArchive.RemoveAsync(guildId, threadId, cancellationToken);
        if (!remove.Removed || remove.Entry is null)
        {
            return new ArchivePriorityRemoveResult(
                HttpStatusCode.NotFound,
                "该帖子不在优先归档列表中",
                null,
                false,
                ArchiveOperationErrorKind.NotFound);
        }

        var auditCardSent = await SendAuditCardAsync(
            NotifierComponent.PriorityArchiveRemoved(guildId, remove.Entry, operatorId),
            guildId,
            cancellationToken);

        _logger.Info(
            "优先归档已移除: GuildId={GuildId}, ThreadId={ThreadId}, OperatorId={OperatorId}",
            guildId, threadId, operatorId);

        return new ArchivePriorityRemoveResult(
            HttpStatusCode.OK,
            null,
            remove.Entry,
            auditCardSent);
    }

    #endregion

    #region 锁帖 / 解锁

    /// <summary>归档并锁定帖子；先写 Discord，成功后才落盘到定时解锁记录。</summary>
    public async Task<ArchiveThreadLockResult> LockThreadAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        string reason,
        DateTimeOffset? expireAt,
        bool onlyExtendExpiration,
        CancellationToken cancellationToken)
    {
        if (guildId == 0)
        {
            return FailThreadLock(HttpStatusCode.BadRequest, "服务器 ID 无效", ArchiveOperationErrorKind.InvalidInput);
        }

        if (threadId == 0)
        {
            return FailThreadLock(HttpStatusCode.BadRequest, "帖子 ID 无效", ArchiveOperationErrorKind.InvalidInput);
        }

        var now = DateTimeOffset.UtcNow;

        if (!TryNormalizeReason(reason, out var normalizedReason, out var reasonError))
        {
            return FailThreadLock(HttpStatusCode.BadRequest, reasonError, ArchiveOperationErrorKind.InvalidInput);
        }

        if (!TryValidateExpireAt(now, expireAt, out var expireError))
        {
            return FailThreadLock(HttpStatusCode.BadRequest, expireError, ArchiveOperationErrorKind.InvalidInput);
        }

        if (!IsGuildConfigured(guildId))
        {
            return FailThreadLock(HttpStatusCode.NotFound, "当前服务器尚未配置归档", ArchiveOperationErrorKind.NotFound);
        }

        var lookup = await GetThreadAsync(guildId, threadId, cancellationToken);
        if (lookup.Thread is not { } thread)
        {
            return FailThreadLock(lookup.StatusCode, lookup.Message, lookup.ErrorKind);
        }

        var protection = CheckPinnedProtection(guildId, thread);
        if (protection is { } conflict)
        {
            return FailThreadLock(conflict.StatusCode, conflict.Message, conflict.ErrorKind);
        }

        // 先锁帖并归档，成功后再落盘；顺序反了会在 Discord 返回 50083 时留下幽灵记录。
        if (!(thread.IsArchived && thread.IsLocked))
        {
            if (!thread.IsArchived)
            {
                var lockAndArchive = await TryModifyAsync(
                    thread,
                    properties =>
                    {
                        properties.Locked = true;
                        properties.Archived = true;
                    },
                    cancellationToken);

                if (!lockAndArchive.Success)
                {
                    return FailThreadLock(lockAndArchive.StatusCode, lockAndArchive.Message, lockAndArchive.ErrorKind);
                }
            }
            else
            {
                // 已归档但未锁定：不能直接改 Locked，先解档再锁定，最后重新归档。
                var unarchiveAndLock = await TryModifyAsync(
                    thread,
                    properties =>
                    {
                        properties.Archived = false;
                        properties.Locked = true;
                    },
                    cancellationToken);

                if (!unarchiveAndLock.Success)
                {
                    return FailThreadLock(
                        unarchiveAndLock.StatusCode,
                        unarchiveAndLock.Message,
                        unarchiveAndLock.ErrorKind);
                }

                var archive = await TryModifyAsync(
                    thread,
                    properties => properties.Archived = true,
                    cancellationToken);

                if (!archive.Success)
                {
                    return FailThreadLock(archive.StatusCode, archive.Message, archive.ErrorKind);
                }
            }
        }

        var entry = new ThreadLockEntry
        {
            ThreadId = thread.Id,
            AuthorId = thread.OwnerId,
            LockedBy = operatorId,
            LockedAt = now,
            Reason = normalizedReason,
            ExpireAt = expireAt,
        };

        var upsert = await _threadLock.AddOrUpdateAsync(
            guildId,
            entry,
            onlyExtendExpiration,
            cancellationToken);

        var auditCardSent = await SendAuditCardAsync(
            NotifierComponent.ThreadLocked(guildId, upsert.EffectiveEntry, upsert.IsUpdated),
            guildId,
            cancellationToken);

        _logger.Info(
            "帖子已锁定: GuildId={GuildId}, ThreadId={ThreadId}, OperatorId={OperatorId}, Updated={Updated}, ExpireAt={ExpireAt}",
            guildId, thread.Id, operatorId, upsert.IsUpdated, upsert.EffectiveEntry.ExpireAt);

        return new ArchiveThreadLockResult(
            HttpStatusCode.OK,
            null,
            upsert.IsUpdated,
            upsert.EffectiveEntry,
            auditCardSent);
    }

    /// <summary>解除帖子锁定，并以 Discord 真实状态为准同步清理本地定时解锁记录。</summary>
    public async Task<ArchiveThreadUnlockResult> UnlockThreadAsync(
        ulong guildId,
        ulong threadId,
        ulong operatorId,
        bool keepArchived,
        CancellationToken cancellationToken)
    {
        if (guildId == 0)
        {
            return FailThreadUnlock(
                HttpStatusCode.BadRequest,
                "服务器 ID 无效",
                ArchiveOperationErrorKind.InvalidInput);
        }

        if (threadId == 0)
        {
            return FailThreadUnlock(
                HttpStatusCode.BadRequest,
                "帖子 ID 无效",
                ArchiveOperationErrorKind.InvalidInput);
        }

        if (!IsGuildConfigured(guildId))
        {
            return FailThreadUnlock(
                HttpStatusCode.NotFound,
                "当前服务器尚未配置归档",
                ArchiveOperationErrorKind.NotFound);
        }

        var lookup = await GetThreadAsync(guildId, threadId, cancellationToken);
        if (lookup.Thread is not { } thread)
        {
            // 帖子已删除：顺手清掉可能残留的定时解锁记录。
            if (lookup.ErrorKind == ArchiveOperationErrorKind.NotFound)
            {
                var removed = await _threadLock.RemoveAsync(guildId, threadId, cancellationToken);
                var auditCardSent = false;

                if (removed.Removed && removed.Entry is not null)
                {
                    auditCardSent = await SendAuditCardAsync(
                        NotifierComponent.ThreadUnlocked(
                            guildId,
                            threadId,
                            removed.Entry.AuthorId,
                            operatorId,
                            wasLocked: false,
                            keepArchived,
                            removed.Entry.Reason,
                            threadNotFound: true),
                        guildId,
                        cancellationToken);
                }

                _logger.Warning(
                    "解锁时帖子已不存在，已清理本地锁帖记录: GuildId={GuildId}, ThreadId={ThreadId}, Cleaned={Cleaned}",
                    guildId, threadId, removed.Removed);

                return new ArchiveThreadUnlockResult(
                    HttpStatusCode.NotFound,
                    removed.Removed
                        ? "找不到该帖子，可能已被删除或无权访问；已清理本地锁帖记录"
                        : "找不到该帖子，可能已被删除或无权访问",
                    false,
                    removed.Entry,
                    removed.Removed,
                    auditCardSent,
                    ArchiveOperationErrorKind.NotFound);
            }

            return FailThreadUnlock(lookup.StatusCode, lookup.Message, lookup.ErrorKind);
        }

        var wasLocked = thread.IsLocked;

        if (wasLocked)
        {
            if (thread.IsArchived)
            {
                var unarchiveAndUnlock = await TryModifyAsync(
                    thread,
                    properties =>
                    {
                        properties.Archived = false;
                        properties.Locked = false;
                    },
                    cancellationToken);

                if (!unarchiveAndUnlock.Success)
                {
                    return FailThreadUnlock(
                        unarchiveAndUnlock.StatusCode,
                        unarchiveAndUnlock.Message,
                        unarchiveAndUnlock.ErrorKind);
                }

                if (keepArchived)
                {
                    var archive = await TryModifyAsync(
                        thread,
                        properties => properties.Archived = true,
                        cancellationToken);

                    if (!archive.Success)
                    {
                        return FailThreadUnlock(archive.StatusCode, archive.Message, archive.ErrorKind);
                    }
                }
            }
            else
            {
                var unlock = await TryModifyAsync(
                    thread,
                    properties =>
                    {
                        properties.Locked = false;
                        if (keepArchived)
                        {
                            properties.Archived = true;
                        }
                    },
                    cancellationToken);

                if (!unlock.Success)
                {
                    return FailThreadUnlock(unlock.StatusCode, unlock.Message, unlock.ErrorKind);
                }
            }
        }

        var removedLocal = await _threadLock.RemoveAsync(guildId, threadId, cancellationToken);
        var auditSent = false;

        if (wasLocked || removedLocal.Removed)
        {
            auditSent = await SendAuditCardAsync(
                NotifierComponent.ThreadUnlocked(
                    guildId,
                    thread.Id,
                    removedLocal.Entry?.AuthorId ?? thread.OwnerId,
                    operatorId,
                    wasLocked,
                    keepArchived,
                    removedLocal.Entry?.Reason),
                guildId,
                cancellationToken);
        }

        _logger.Info(
            "帖子已解锁: GuildId={GuildId}, ThreadId={ThreadId}, OperatorId={OperatorId}, WasLocked={WasLocked}, KeepArchived={KeepArchived}, RemovedLocal={RemovedLocal}",
            guildId, thread.Id, operatorId, wasLocked, keepArchived, removedLocal.Removed);

        return new ArchiveThreadUnlockResult(
            HttpStatusCode.OK,
            null,
            wasLocked,
            removedLocal.Entry,
            false,
            auditSent);
    }

    /// <summary>
    /// 处理本服所有到期的临时锁帖（每轮归档调用），返回本轮成功自动解锁的帖子数量。
    /// 内部完整兜底，任何失败都不会打断主归档流程。
    /// </summary>
    public async Task<int> ProcessExpiredLocksAsync(ulong guildId, CancellationToken cancellationToken)
    {
        var unlockedCount = 0;

        try
        {
            var now = DateTimeOffset.UtcNow;
            var due = _threadLock.GetDueUnlocks(guildId, now);
            if (due.Count == 0)
            {
                return 0;
            }

            _logger.Info("发现 {Count} 个到期锁帖待处理: GuildId={GuildId}", due.Count, guildId);

            foreach (var entry in due)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (await ProcessSingleExpiredLockAsync(guildId, entry, cancellationToken))
                    {
                        unlockedCount++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await HandleUnlockFailureAsync(guildId, entry, ex, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理到期锁帖时发生未预期异常: GuildId={GuildId}", guildId);
        }

        return unlockedCount;
    }

    private async Task<bool> ProcessSingleExpiredLockAsync(
        ulong guildId,
        ThreadLockEntry entry,
        CancellationToken cancellationToken)
    {
        var lookup = await GetThreadAsync(guildId, entry.ThreadId, cancellationToken);

        if (lookup.Thread is not { } thread)
        {
            if (lookup.ErrorKind is ArchiveOperationErrorKind.NotFound)
            {
                var removed = await _threadLock.RemoveAsync(
                    guildId,
                    entry.ThreadId,
                    cancellationToken,
                    expectedLockedAt: entry.LockedAt);
                _logger.Info(
                    "到期锁帖的目标帖子已删除，自动清理本地记录: GuildId={GuildId}, ThreadId={ThreadId}, Removed={Removed}",
                    guildId, entry.ThreadId, removed.Removed);
                return false;
            }

            if (lookup.ErrorKind is ArchiveOperationErrorKind.InvalidInput
                or ArchiveOperationErrorKind.GuildMismatch)
            {
                var removed = await _threadLock.RemoveAsync(
                    guildId,
                    entry.ThreadId,
                    cancellationToken,
                    expectedLockedAt: entry.LockedAt);
                _logger.Warning(
                    "到期锁帖的目标不是本服帖子，自动清理本地记录: GuildId={GuildId}, ThreadId={ThreadId}, Removed={Removed}",
                    guildId, entry.ThreadId, removed.Removed);
                return false;
            }

            throw lookup.Error ?? new InvalidOperationException(lookup.Message ?? "获取帖子失败");
        }

        var wasLocked = thread.IsLocked;

        if (wasLocked)
        {
            // 保持归档：已归档先解档解锁，再重新归档；未归档则直接解锁并归档。
            if (thread.IsArchived)
            {
                await ModifyOrThrowAsync(
                    thread,
                    properties =>
                    {
                        properties.Archived = false;
                        properties.Locked = false;
                    },
                    cancellationToken);

                await ModifyOrThrowAsync(
                    thread,
                    properties => properties.Archived = true,
                    cancellationToken);
            }
            else
            {
                await ModifyOrThrowAsync(
                    thread,
                    properties =>
                    {
                        properties.Locked = false;
                        properties.Archived = true;
                    },
                    cancellationToken);
            }
        }

        var removedResult = await _threadLock.RemoveAsync(
            guildId,
            entry.ThreadId,
            cancellationToken,
            expectedLockedAt: entry.LockedAt);

        if (!removedResult.Removed)
        {
            _logger.Warning(
                "到期自动解锁期间该帖锁帖记录已被并发更新或移除，跳过本地清理与通知: GuildId={GuildId}, ThreadId={ThreadId}",
                guildId, entry.ThreadId);
            return false;
        }

        await SendAuditCardAsync(
            NotifierComponent.ThreadAutoUnlocked(guildId, entry, wasLocked),
            guildId,
            cancellationToken);

        _logger.Info(
            "到期锁帖已自动解锁: GuildId={GuildId}, ThreadId={ThreadId}, WasLocked={WasLocked}",
            guildId, entry.ThreadId, wasLocked);
        return true;
    }

    private async Task HandleUnlockFailureAsync(
        ulong guildId,
        ThreadLockEntry entry,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var detail = DescribeException(exception);
        var nextRetryAt = DateTimeOffset.UtcNow + UnlockRetryDelay;

        var failure = await _threadLock.RecordUnlockFailureAsync(
            guildId,
            entry.ThreadId,
            nextRetryAt,
            MaxUnlockAttempts,
            cancellationToken,
            expectedLockedAt: entry.LockedAt);

        if (failure.Entry is null)
        {
            _logger.Info(
                "到期自动解锁失败但记录已被并发更新或移除，跳过重试计数: GuildId={GuildId}, ThreadId={ThreadId}",
                guildId, entry.ThreadId);
            return;
        }

        if (failure.Exhausted)
        {
            _logger.Error(
                exception,
                "自动解锁连续失败 {Attempts} 次，已停止重试: GuildId={GuildId}, ThreadId={ThreadId}",
                failure.Attempts, guildId, entry.ThreadId);
            _healthReporter.ReportIncident(
                "ThreadLock",
                IncidentSeverity.Warning,
                $"到期锁帖自动解锁重试耗尽: 帖子 {entry.ThreadId}",
                detail,
                $"unlock-exhausted:{guildId}:{entry.ThreadId}");

            await SendAuditCardAsync(
                NotifierComponent.ThreadAutoUnlockFailed(guildId, entry, failure.Attempts, detail),
                guildId,
                cancellationToken);
            return;
        }

        _logger.Warning(
            exception,
            "自动解锁失败，将在 {NextRetryAt} 重试 ({Attempts}/{MaxAttempts}): GuildId={GuildId}, ThreadId={ThreadId}",
            nextRetryAt, failure.Attempts, MaxUnlockAttempts, guildId, entry.ThreadId);
    }

    #endregion

    #region 公共校验与 Discord 访问

    private static bool TryNormalizeReason(string? reason, out string normalized, out string error)
    {
        normalized = reason?.Trim() ?? string.Empty;
        error = string.Empty;

        if (normalized.Length == 0)
        {
            error = "原因不能为空";
            return false;
        }

        if (normalized.Length > MaxReasonLength)
        {
            error = $"原因不能超过 {MaxReasonLength} 字";
            return false;
        }

        return true;
    }

    private static bool TryValidateExpireAt(
        DateTimeOffset now,
        DateTimeOffset? expireAt,
        out string error)
    {
        error = string.Empty;

        if (expireAt is not { } value)
        {
            return true;
        }

        if (value <= now || value > now + MaxExpirationWindow)
        {
            error = "到期时间必须在当前时间之后且不超过 3650 天";
            return false;
        }

        return true;
    }

    private bool IsGuildConfigured(ulong guildId)
        => _configLoader.Value.GuildConfigs.ContainsKey(guildId);

    private PinnedConflict? CheckPinnedProtection(ulong guildId, RestThreadChannel thread)
    {
        // 置顶保护始终优先于优先归档与锁帖。
        if (thread.Flags.HasFlag(ChannelFlags.Pinned))
        {
            return new PinnedConflict(
                HttpStatusCode.Conflict,
                "该帖子处于置顶状态，置顶保护的优先级更高，不能执行该操作",
                ArchiveOperationErrorKind.PinnedProtected);
        }

        if (_pinnedMonitoring.HasPendingAlertForThread(guildId, thread.Id))
        {
            return new PinnedConflict(
                HttpStatusCode.Conflict,
                "该帖子存在待处理的置顶监控告警，请先处理告警后再执行该操作",
                ArchiveOperationErrorKind.PendingAlertConflict);
        }

        return null;
    }

    private async Task<ThreadLookup> GetThreadAsync(
        ulong guildId,
        ulong threadId,
        CancellationToken cancellationToken)
    {
        try
        {
            var channel = await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync<RestChannel?>(
                    async _ => await _client.Rest.GetChannelAsync(threadId),
                    token),
                cancellationToken);

            if (channel is null)
            {
                _logger.Warning("获取帖子返回空(404): ThreadId={ThreadId}", threadId);
                return new ThreadLookup(
                    null,
                    HttpStatusCode.NotFound,
                    "找不到该帖子，可能已被删除或无权访问",
                    ArchiveOperationErrorKind.NotFound,
                    null);
            }

            if (channel is not RestThreadChannel thread)
            {
                return new ThreadLookup(
                    null,
                    HttpStatusCode.BadRequest,
                    "目标频道不是帖子（线程）",
                    ArchiveOperationErrorKind.InvalidInput,
                    null);
            }

            if (thread.GuildId != guildId)
            {
                return new ThreadLookup(
                    null,
                    HttpStatusCode.NotFound,
                    "目标帖子不属于当前服务器",
                    ArchiveOperationErrorKind.GuildMismatch,
                    null);
            }

            return new ThreadLookup(thread, HttpStatusCode.OK, null, ArchiveOperationErrorKind.None, null);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            _logger.Warning("获取帖子失败(404): ThreadId={ThreadId}", threadId);
            return new ThreadLookup(
                null,
                HttpStatusCode.NotFound,
                "找不到该帖子，可能已被删除或无权访问",
                ArchiveOperationErrorKind.NotFound,
                ex);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.Warning("获取帖子被拒绝(403): ThreadId={ThreadId}", threadId);
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Error,
                $"缺少访问帖子权限 (403): GuildId={guildId}",
                $"获取帖子被拒绝: ThreadId={threadId}",
                $"perm-403:{guildId}");
            return new ThreadLookup(
                null,
                HttpStatusCode.Forbidden,
                "Bot 无权访问该帖子，请检查频道权限",
                ArchiveOperationErrorKind.Forbidden,
                ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "获取帖子信息失败: ThreadId={ThreadId}", threadId);
            return new ThreadLookup(
                null,
                HttpStatusCode.InternalServerError,
                "获取帖子信息失败",
                ArchiveOperationErrorKind.Internal,
                ex);
        }
    }

    private async Task<ModifyOutcome> TryModifyAsync(
        RestThreadChannel thread,
        Action<ThreadChannelProperties> action,
        CancellationToken cancellationToken)
    {
        try
        {
            await _httpRetryPolicy.ExecuteAsync(
                token => _rateLimitedExecutor.WriteAndWaitAsync(
                    async _ => await thread.ModifyAsync(action),
                    token),
                cancellationToken);

            _healthReporter.ResolveIncidentIfActive(
                "Discord",
                $"perm-403:{thread.GuildId}",
                $"服务器 {thread.GuildId} 管理线程权限已恢复");
            return new ModifyOutcome(true, HttpStatusCode.OK, null, ArchiveOperationErrorKind.None, null);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            _logger.Warning("修改帖子失败(404)，帖子可能已被删除: ThreadId={ThreadId}", thread.Id);
            return new ModifyOutcome(
                false,
                HttpStatusCode.NotFound,
                "找不到该帖子，可能已被删除或无权访问",
                ArchiveOperationErrorKind.NotFound,
                ex);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.Error(
                ex,
                "修改帖子被拒绝(403)，Bot 可能缺少「管理线程 / 管理帖子」权限: ThreadId={ThreadId}",
                thread.Id);
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Error,
                $"缺少管理线程权限 (403): GuildId={thread.GuildId}",
                $"修改帖子被拒绝: ThreadId={thread.Id}",
                $"perm-403:{thread.GuildId}");
            return new ModifyOutcome(
                false,
                HttpStatusCode.Forbidden,
                "Bot 无权操作该帖子，请检查「管理线程」权限",
                ArchiveOperationErrorKind.Forbidden,
                ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "修改帖子失败: ThreadId={ThreadId}", thread.Id);
            return new ModifyOutcome(
                false,
                HttpStatusCode.InternalServerError,
                "操作帖子失败",
                ArchiveOperationErrorKind.Internal,
                ex);
        }
    }

    private async Task ModifyOrThrowAsync(
        RestThreadChannel thread,
        Action<ThreadChannelProperties> action,
        CancellationToken cancellationToken)
    {
        var outcome = await TryModifyAsync(thread, action, cancellationToken);
        if (!outcome.Success)
        {
            throw outcome.Error ?? new InvalidOperationException(outcome.Message ?? "修改帖子失败");
        }
    }

    private async Task<bool> SendAuditCardAsync(
        MessageComponent card,
        ulong guildId,
        CancellationToken cancellationToken)
    {
        try
        {
            var message = await _notifier.ToAuditLogChannel(
                card,
                guildId,
                cancellationToken,
                AllowedMentions.None);
            return message is not null;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "发送审计卡片失败: GuildId={GuildId}", guildId);
            return false;
        }
    }

    private static string DescribeException(Exception exception)
    {
        if (exception is HttpException httpException && httpException.HttpCode == HttpStatusCode.Forbidden)
        {
            return "Bot 缺少「管理线程」权限 (403)";
        }

        return exception.Message.Slice(200);
    }

    private static ArchivePriorityAddResult FailPriorityAdd(
        HttpStatusCode statusCode,
        string? message,
        ArchiveOperationErrorKind errorKind)
        => new(statusCode, message, false, null, false, false, errorKind);

    private static ArchiveThreadLockResult FailThreadLock(
        HttpStatusCode statusCode,
        string? message,
        ArchiveOperationErrorKind errorKind)
        => new(statusCode, message, false, null, false, errorKind);

    private static ArchiveThreadUnlockResult FailThreadUnlock(
        HttpStatusCode statusCode,
        string? message,
        ArchiveOperationErrorKind errorKind)
        => new(statusCode, message, false, null, false, false, errorKind);

    #endregion

    #region 内部结构

    private readonly record struct PinnedConflict(
        HttpStatusCode StatusCode,
        string Message,
        ArchiveOperationErrorKind ErrorKind);

    private readonly record struct ThreadLookup(
        RestThreadChannel? Thread,
        HttpStatusCode StatusCode,
        string? Message,
        ArchiveOperationErrorKind ErrorKind,
        Exception? Error);

    private readonly record struct ModifyOutcome(
        bool Success,
        HttpStatusCode StatusCode,
        string? Message,
        ArchiveOperationErrorKind ErrorKind,
        Exception? Error);

    #endregion
}
