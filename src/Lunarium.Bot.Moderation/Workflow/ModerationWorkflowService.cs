using System.Collections.Concurrent;
using System.Threading.Channels;
using Discord;
using Discord.WebSocket;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Moderation.Component;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Health;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.Workflow;

/// <summary>
/// 风控核心工作流协调器：串联消息采集、规则检测、防抖合并、异步 AI 预审队列、
/// 幽灵顶帖定时巡检、卡片状态流转以及管理员按钮/命令处置。
/// </summary>
public sealed class ModerationWorkflowService : IAsyncDisposable
{
    private const int TriageWorkerCount = 3;
    private const int MaxDeferredTriggersPerUser = 32;
    private static readonly TimeSpan AiDismissCooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RecentCaseMergeWindow = TimeSpan.FromMinutes(10);

    private readonly ILogger _logger;
    private readonly ILogger _audit;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly ForumMessageCache _cache;
    private readonly RuleDetectionEngine _ruleEngine;
    private readonly MessageDeleteTracker _deleteTracker;
    private readonly ModerationTriageService _triageService;
    private readonly ViolationLedgerService _ledger;
    private readonly ScriptPenaltyService? _scriptPenalties;
    private readonly ModerationCaseStore _caseStore;
    private readonly EnforcementExecutor _executor;
    private readonly IDiscordEnforcementGateway _discordGateway;
    private readonly IModerationHealthReporter _healthReporter;

    private readonly Channel<DetectionTrigger> _triageChannel = Channel.CreateBounded<DetectionTrigger>(
        new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
        });

    private readonly object _dispatchLock = new();
    private readonly HashSet<(ulong GuildId, ulong UserId)> _inFlightUsers = [];
    private readonly Dictionary<(ulong GuildId, ulong UserId), Queue<DetectionTrigger>> _deferredQueues = new();
    private readonly ConcurrentDictionary<(ulong GuildId, ulong UserId, ModerationRuleKind Rule), DateTimeOffset> _dismissCooldowns = new();
    private readonly ConcurrentDictionary<(ulong GuildId, ulong UserId), SemaphoreSlim> _userGates = new();

    private CancellationTokenSource? _runCts;
    private List<Task> _backgroundTasks = [];
    private int _started;

    public ModerationWorkflowService(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        ForumMessageCache cache,
        RuleDetectionEngine ruleEngine,
        MessageDeleteTracker deleteTracker,
        ModerationTriageService triageService,
        ViolationLedgerService ledger,
        ModerationCaseStore caseStore,
        EnforcementExecutor executor,
        IDiscordEnforcementGateway discordGateway,
        ScriptPenaltyService? scriptPenalties = null)
        : this(
            logger,
            configLoader,
            cache,
            ruleEngine,
            deleteTracker,
            triageService,
            ledger,
            caseStore,
            executor,
            discordGateway,
            scriptPenalties,
            healthReporter: null)
    {
    }

    internal ModerationWorkflowService(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        ForumMessageCache cache,
        RuleDetectionEngine ruleEngine,
        MessageDeleteTracker deleteTracker,
        ModerationTriageService triageService,
        ViolationLedgerService ledger,
        ModerationCaseStore caseStore,
        EnforcementExecutor executor,
        IDiscordEnforcementGateway discordGateway,
        ScriptPenaltyService? scriptPenalties,
        IModerationHealthReporter? healthReporter)
    {
        _logger = logger.ForContext("Workflow.ModerationWorkflowService");
        _audit = logger.ForContext("Audit.ModerationWorkflow");
        _configLoader = configLoader;
        _cache = cache;
        _ruleEngine = ruleEngine;
        _deleteTracker = deleteTracker;
        _triageService = triageService;
        _ledger = ledger;
        _scriptPenalties = scriptPenalties;
        _caseStore = caseStore;
        _executor = executor;
        _discordGateway = discordGateway;
        _healthReporter = healthReporter ?? NullModerationHealthReporter.Instance;
    }

    public void Start()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return;
        }

        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;
        var tasks = new List<Task>(TriageWorkerCount);

        for (var i = 0; i < TriageWorkerCount; i++)
        {
            var workerId = i + 1;
            tasks.Add(Task.Run(() => RunTriageWorkerAsync(workerId, token), CancellationToken.None));
        }

        _backgroundTasks = tasks;

        _logger.Info("风控工作流已启动: TriageWorkers={Workers}", TriageWorkerCount);
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _started, 0) == 0)
        {
            return;
        }

        _triageChannel.Writer.TryComplete();
        lock (_dispatchLock)
        {
            _deferredQueues.Clear();
        }
        if (_runCts is not null)
        {
            await _runCts.CancelAsync();
        }

        if (_backgroundTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(_backgroundTasks).WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "停止风控后台任务时超时或异常");
            }
        }

        _runCts?.Dispose();
        _runCts = null;

        await _cache.SaveAndFlushAsync(force: true);
        _logger.Info("风控工作流已停止并完成缓存刷新");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    #region Gateway 事件入口

    /// <summary>处理监控论坛帖内的新消息（绝不抛出阻断 Gateway）。</summary>
    public async Task HandleMessageReceivedAsync(SocketMessage rawMessage)
    {
        try
        {
            if (rawMessage is not SocketUserMessage userMessage
                || userMessage.Author.IsBot
                || userMessage.Author.IsWebhook)
            {
                return;
            }

            if (userMessage.Channel is not SocketThreadChannel thread)
            {
                return;
            }

            var guild = thread.Guild;
            if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var guildConfig))
            {
                return;
            }

            var forumId = thread.ParentChannel?.Id ?? 0;
            if (forumId == 0 || !guildConfig.MonitorForumChannelIds.Contains(forumId))
            {
                return;
            }

            var isExemptAuthor = IsExemptUser(userMessage.Author as SocketGuildUser, guildConfig);

            var ownerId = ((IThreadChannel)thread).OwnerId;
            if (ownerId == 0)
            {
                var cachedMeta = _cache.GetThreadMeta(guild.Id, thread.Id);
                ownerId = cachedMeta?.OwnerId ?? 0;
                if (ownerId == 0)
                {
                    ownerId = await _discordGateway.FetchThreadOwnerIdAsync(thread.Id, CancellationToken.None);
                }
            }

            var displayName = (userMessage.Author as SocketGuildUser)?.DisplayName
                              ?? userMessage.Author.GlobalName
                              ?? userMessage.Author.Username;

            var categoryId = thread.ParentChannel is INestedChannel nestedParent
                ? nestedParent.CategoryId ?? 0
                : 0;
            var threadMeta = new CachedThreadMeta
            {
                ThreadId = thread.Id,
                GuildId = guild.Id,
                ForumChannelId = forumId,
                CategoryId = categoryId,
                ForumName = thread.ParentChannel?.Name ?? string.Empty,
                Title = thread.Name ?? string.Empty,
                OwnerId = ownerId,
                CreatedAt = thread.CreatedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            var rawInput = MessageAnalyzer.FromDiscordMessage(
                userMessage,
                guild.Id,
                forumId,
                thread.Id,
                displayName,
                isExemptAuthor: isExemptAuthor);

            var analyzed = MessageAnalyzer.Analyze(rawInput, guildConfig.Thresholds.MinSubstantiveChars);
            var recorded = _cache.RecordMessage(analyzed, threadMeta, guildConfig.Thresholds);

            // 管理/豁免身份组发言与只读模式下的发言仍写入缓存，以便保留 24h 上下文并提供他人回复对话豁免，但永不触发规则。
            if (isExemptAuthor || !guildConfig.Mode.AllowsDetection())
            {
                return;
            }

            var trigger = _ruleEngine.EvaluateOnMessage(recorded, threadMeta, guildConfig.Thresholds);
            if (trigger is not null)
            {
                EnqueueOrMergeTrigger(trigger);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理论坛消息检测异常: MessageId={MessageId}", rawMessage.Id);
            _healthReporter.ReportIncident(
                "Workflow",
                IncidentSeverity.Warning,
                "处理论坛消息检测异常",
                $"MessageId={rawMessage.Id} ({ex.GetType().Name}): {ex.Message}",
                "message-pipeline");
        }
    }

    /// <summary>处理消息删除事件：保留删消息记录于滑窗缓存，仅对短命低信息量自删补查 Audit Log 并侦测秒删脚本。</summary>
    public Task HandleMessageDeletedAsync(
        Cacheable<IMessage, ulong> cachedMessage,
        Cacheable<IMessageChannel, ulong> cachedChannel)
    {
        try
        {
            if (!TryResolveDeletedMessageTarget(cachedMessage.Id, cachedChannel.Id, out var guildId, out var guildConfig))
            {
                return Task.CompletedTask;
            }

            if (!guildConfig.Mode.AllowsDetection())
            {
                // 只读模式下仅保留本地滑窗删除标记，不查 Discord Audit Log，也不触发脚本检测。
                _cache.MarkDeleted(guildId, cachedMessage.Id, DateTimeOffset.UtcNow, DeleteActorKind.Unknown);
                return Task.CompletedTask;
            }

            var thresholds = guildConfig.Thresholds;
            var deletedAt = DateTimeOffset.UtcNow;
            var token = _runCts?.Token ?? CancellationToken.None;
            // 不阻塞 Gateway：进入 Task.Run 前先采样 deletedAt，后台异步补查短删 Audit Log 留证。
            _ = Task.Run(async () =>
            {
                try
                {
                    var trigger = await _deleteTracker.HandleMessageDeletedAsync(
                        guildId,
                        cachedMessage.Id,
                        deletedAt,
                        thresholds,
                        token);
                    if (trigger is not null)
                    {
                        EnqueueOrMergeTrigger(trigger);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "处理删消息追踪与脚本检测异常: GuildId={GuildId}, MessageId={MessageId}",
                        guildId, cachedMessage.Id);
                    _healthReporter.ReportIncident(
                        "Workflow",
                        IncidentSeverity.Warning,
                        "处理删消息追踪与脚本检测异常",
                        $"GuildId={guildId}, MessageId={cachedMessage.Id} ({ex.GetType().Name}): {ex.Message}",
                        "message-pipeline");
                }
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "派发删消息事件失败: MessageId={MessageId}", cachedMessage.Id);
            _healthReporter.ReportIncident(
                "Workflow",
                IncidentSeverity.Warning,
                "处理删消息追踪与脚本检测异常",
                $"MessageId={cachedMessage.Id} ({ex.GetType().Name}): {ex.Message}",
                "message-pipeline");
        }

        return Task.CompletedTask;
    }

    internal bool TryResolveDeletedMessageTarget(
        ulong messageId,
        ulong channelId,
        out ulong guildId,
        out GuildConfig guildConfig)
    {
        guildId = 0;
        guildConfig = null!;

        // 直接从本地 24h 滑窗缓存按全局唯一消息 ID 反查：
        // 1) 即使老活跃帖或重连后尚未进入 Discord.Net Socket 线程缓存，依然可正常命中删消息与秒删脚本追踪；
        // 2) 非监控频道或未缓存消息零开销直接跳过，避免无意义派发后台任务。
        var cached = _cache.FindMessageById(messageId);
        if (cached is null || (channelId != 0 && cached.ThreadId != channelId))
        {
            return false;
        }

        if (!_configLoader.Value.GuildConfigs.TryGetValue(cached.GuildId, out var resolvedConfig)
            || !resolvedConfig.MonitorForumChannelIds.Contains(cached.ForumChannelId))
        {
            return false;
        }

        guildId = cached.GuildId;
        guildConfig = resolvedConfig;
        return true;
    }

    internal async Task<DetectionTrigger?> HandleMessageDeletedForTestAsync(
        ulong messageId,
        ulong channelId,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken)
    {
        if (!TryResolveDeletedMessageTarget(messageId, channelId, out var guildId, out var guildConfig))
        {
            return null;
        }

        if (!guildConfig.Mode.AllowsDetection())
        {
            _cache.MarkDeleted(guildId, messageId, deletedAt, DeleteActorKind.Unknown);
            return null;
        }

        return await _deleteTracker.HandleMessageDeletedAsync(guildId, messageId, deletedAt, guildConfig.Thresholds, cancellationToken);
    }

    #endregion

    #region 管理员审单与斜杠命令操作

    /// <summary>管理员点击「✅ 按建议执行」。</summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> ApproveRecommendedAsync(
        int caseId,
        ulong actorId,
        CancellationToken cancellationToken)
    {
        var modCase = _caseStore.GetCase(caseId);
        if (modCase is null)
        {
            return (false, $"未找到单据 {ModerationCase.FormatId(caseId)}", null);
        }

        if (!_configLoader.Value.GuildConfigs.TryGetValue(modCase.GuildId, out var guildConfig))
        {
            return (false, "当前配置中已没有该服务器", modCase);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), modCase);
        }

        var status = _ledger.GetUserStatus(modCase.GuildId, modCase.TargetUserId, guildConfig.Thresholds.CleanResetDays, DateTimeOffset.UtcNow);
        var recommendedTier = ResolveRecommendedTier(modCase, status);
        var defaultReason = BuildDefaultEffectiveReason(modCase);

        var result = await _executor.ExecuteCaseAsync(
            caseId,
            new CaseExecutionInput
            {
                Tier = recommendedTier,
                ApplyOpThreadPenalty = modCase.IsOpViolation,
                EffectiveReason = defaultReason,
                DmNoticeReason = null,
                PublicityChannelId = guildConfig.PublicityChannelId,
                AppealChannelId = guildConfig.AppealChannelId,
                CleanResetDays = guildConfig.Thresholds.CleanResetDays,
            },
            actorId,
            cancellationToken);

        if (result.Case is not null)
        {
            await SyncCaseCardsAsync(result.Case, guildConfig, cancellationToken);
        }

        return result;
    }

    /// <summary>管理员提交「⚙️ 自定义 / 跳级执行」Modal。</summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> ApproveCustomAsync(
        int caseId,
        ulong actorId,
        int tier,
        string? customReason,
        int? customTimeoutMinutes,
        bool disableTimeout,
        ThreadEnforcementAction? customThreadAction,
        int? customThreadDurationMinutes,
        bool customThreadPermanent,
        CancellationToken cancellationToken)
    {
        var modCase = _caseStore.GetCase(caseId);
        if (modCase is null)
        {
            return (false, $"未找到单据 {ModerationCase.FormatId(caseId)}", null);
        }

        if (!_configLoader.Value.GuildConfigs.TryGetValue(modCase.GuildId, out var guildConfig))
        {
            return (false, "当前配置中已没有该服务器", modCase);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), modCase);
        }

        var effectiveReason = string.IsNullOrWhiteSpace(customReason)
            ? BuildDefaultEffectiveReason(modCase)
            : customReason.Trim();

        var result = await _executor.ExecuteCaseAsync(
            caseId,
            new CaseExecutionInput
            {
                Tier = tier,
                ApplyOpThreadPenalty = modCase.IsOpViolation,
                EffectiveReason = effectiveReason,
                DmNoticeReason = string.IsNullOrWhiteSpace(customReason) ? null : customReason.Trim(),
                CustomTimeoutMinutes = customTimeoutMinutes,
                DisableTimeout = disableTimeout,
                CustomThreadAction = customThreadAction,
                CustomThreadDurationMinutes = customThreadDurationMinutes,
                CustomThreadPermanent = customThreadPermanent,
                PublicityChannelId = guildConfig.PublicityChannelId,
                AppealChannelId = guildConfig.AppealChannelId,
                CleanResetDays = guildConfig.Thresholds.CleanResetDays,
            },
            actorId,
            cancellationToken);

        if (result.Case is not null)
        {
            await SyncCaseCardsAsync(result.Case, guildConfig, cancellationToken);
        }

        return result;
    }

    /// <summary>管理员点击「❌ 误报忽略」。</summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> DismissByStaffAsync(
        int caseId,
        ulong actorId,
        CancellationToken cancellationToken)
    {
        using var caseLock = await _caseStore.AcquireCaseLockAsync(caseId, cancellationToken);
        var current = _caseStore.GetCase(caseId);
        if (current is null)
        {
            return (false, $"未找到单据 {ModerationCase.FormatId(caseId)}", null);
        }

        if (current.Status != ModerationCaseStatus.PendingReview)
        {
            return (false, $"单据 {current} 当前状态为 {current.Status}，不可忽略", current);
        }

        if (!_configLoader.Value.GuildConfigs.TryGetValue(current.GuildId, out var guildConfig))
        {
            return (false, "当前配置中已没有该服务器", current);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), current);
        }

        var updated = (await _caseStore.UpdateCaseAsync(caseId, c =>
        {
            var now = DateTimeOffset.UtcNow;
            c.Status = ModerationCaseStatus.DismissedByStaff;
            c.ClosedAt ??= now;
            c.OperationLogs.Add(new CaseOperationLog
            {
                Timestamp = now,
                ActorId = actorId,
                Action = "判定误报忽略",
                Detail = "管理员人工复核后判定不构成违规，不计入账本",
            });
        }))!;

        await SyncCaseCardsAsync(updated, guildConfig, cancellationToken);

        _audit.Info(
            "单据判定误报忽略: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, ActorId={ActorId}",
            updated, updated.GuildId, updated.TargetUserId, actorId);

        return (true, null, updated);
    }

    /// <summary>管理员点击 AI 放行灰卡上的「⬆️ 人工捞回转审」。</summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> ReopenAiDismissedAsync(
        int caseId,
        ulong actorId,
        CancellationToken cancellationToken)
    {
        using var caseLock = await _caseStore.AcquireCaseLockAsync(caseId, cancellationToken);
        var current = _caseStore.GetCase(caseId);
        if (current is null)
        {
            return (false, $"未找到单据 {ModerationCase.FormatId(caseId)}", null);
        }

        if (current.Status != ModerationCaseStatus.DismissedByAi)
        {
            return (false, $"单据 {current} 当前状态为 {current.Status}，无需重复捞回", current);
        }

        if (!_configLoader.Value.GuildConfigs.TryGetValue(current.GuildId, out var guildConfig))
        {
            return (false, "当前配置中已没有该服务器", current);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), current);
        }

        var noticeChannelId = current.ReviewChannelId != 0 ? current.ReviewChannelId : guildConfig.ReviewChannelId;
        var noticeMessageId = current.ReviewDismissNoticeMessageId;

        var updated = (await _caseStore.UpdateCaseAsync(caseId, c =>
        {
            var now = DateTimeOffset.UtcNow;
            c.Status = ModerationCaseStatus.PendingReview;
            c.PendingReviewSince = now;
            c.ReviewChannelId = guildConfig.ReviewChannelId;
            c.OperationLogs.Add(new CaseOperationLog
            {
                Timestamp = now,
                ActorId = actorId,
                Action = "人工捞回转审",
                Detail = "管理员将 AI 放行记录转为待人工审批单据",
            });
        }))!;

        // 1. 向管理审批频道发送正式待审卡片
        var userStatus = _ledger.GetUserStatus(updated.GuildId, updated.TargetUserId, guildConfig.Thresholds.CleanResetDays, DateTimeOffset.UtcNow);
        var scriptStatus = _scriptPenalties?.GetUserStatus(updated.GuildId, updated.TargetUserId);
        var reviewCard = ModerationCardBuilder.BuildReviewCard(updated, userStatus, scriptStatus, guildConfig.ReviewTimeoutMinutes);
        var (reviewMsgId, sendErr) = await _discordGateway.SendCardAsync(guildConfig.ReviewChannelId, reviewCard, cancellationToken);

        if (reviewMsgId != 0)
        {
            _healthReporter.ResolveIncidentIfActive(
                "Discord",
                $"review-card-send:{updated.GuildId}",
                "待审卡片发送已恢复正常");
            updated = (await _caseStore.UpdateCaseAsync(caseId, c => c.ReviewMessageId = reviewMsgId))!;
        }
        else
        {
            _logger.Error("人工捞回发送待审卡片失败: Case={Case}, ChannelId={ChannelId}, Error={Error}",
                updated, guildConfig.ReviewChannelId, sendErr ?? "unknown");
            _healthReporter.ReportIncident(
                "Discord",
                IncidentSeverity.Error,
                "发送管理待审卡片失败",
                $"Case={updated}, ChannelId={guildConfig.ReviewChannelId}, Error={sendErr ?? "unknown"}",
                $"review-card-send:{updated.GuildId}");
        }

        // 2. 原地把日志频道里的 AI 灰卡更新为「已人工捞回」
        if (updated.AuditLogChannelId != 0 && updated.AuditLogMessageId != 0)
        {
            var refreshedGrey = ModerationCardBuilder.BuildAiDismissedLogCard(updated, reopenedByActorId: actorId);
            await _discordGateway.EditCardAsync(updated.AuditLogChannelId, updated.AuditLogMessageId, refreshedGrey, cancellationToken);
        }

        // 3. 原地把管理频道的 AI Dismiss 短卡片追加「已人工捞回转审」
        if (noticeChannelId != 0 && noticeMessageId != 0)
        {
            var refreshedNotice = ModerationCardBuilder.BuildReviewDismissNoticeCard(updated, reopenedByActorId: actorId);
            await _discordGateway.EditCardAsync(noticeChannelId, noticeMessageId, refreshedNotice, cancellationToken);
        }

        _audit.Info(
            "AI 放行单据人工捞回转审: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, ActorId={ActorId}",
            updated, updated.GuildId, updated.TargetUserId, actorId);

        return (true, null, updated);
    }

    /// <summary>管理员点击「🔄 重试失败步骤」。</summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> RetryFailedCaseAsync(
        int caseId,
        ulong actorId,
        CancellationToken cancellationToken)
    {
        var current = _caseStore.GetCase(caseId);
        if (current is null)
        {
            return (false, $"未找到单据 {ModerationCase.FormatId(caseId)}", null);
        }

        if (!_configLoader.Value.GuildConfigs.TryGetValue(current.GuildId, out var guildConfig))
        {
            return (false, "当前配置中已没有该服务器", current);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), current);
        }

        var result = await _executor.ExecuteCaseAsync(caseId, initialInput: null, actorId, cancellationToken);
        if (result.Case is not null)
        {
            await SyncCaseCardsAsync(result.Case, guildConfig, cancellationToken);
        }

        return result;
    }

    /// <summary>管理员点击「✅ 标记人工接管结案」。</summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> MarkManuallyResolvedAsync(
        int caseId,
        ulong actorId,
        CancellationToken cancellationToken)
    {
        var current = _caseStore.GetCase(caseId);
        if (current is null)
        {
            return (false, $"未找到单据 {ModerationCase.FormatId(caseId)}", null);
        }

        if (!_configLoader.Value.GuildConfigs.TryGetValue(current.GuildId, out var guildConfig))
        {
            return (false, "当前配置中已没有该服务器", current);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), current);
        }

        var result = await _executor.MarkManuallyResolvedAsync(caseId, actorId, cancellationToken);
        if (result.Case is not null)
        {
            await SyncCaseCardsAsync(result.Case, guildConfig, cancellationToken);
        }

        return result;
    }

    /// <summary><c>/风控 处罚</c>：创建手动处罚单据并立即走同一套幂等执行 + 脱敏公示 + 留痕链路。</summary>
    public async Task<(bool Accepted, string? Error, ModerationCase? Case)> CreateAndExecuteManualCaseAsync(
        ulong guildId,
        ulong targetUserId,
        string targetDisplayName,
        ulong actorId,
        int tier,
        string reason,
        IReadOnlyList<ulong> involvedThreadIds,
        bool applyOpThreadPenalty,
        int? customTimeoutMinutes,
        bool disableTimeout,
        ThreadEnforcementAction? customThreadAction,
        int? customThreadDurationMinutes,
        bool customThreadPermanent,
        CancellationToken cancellationToken)
    {
        if (!_configLoader.Value.GuildConfigs.TryGetValue(guildId, out var guildConfig))
        {
            return (false, "当前服务器尚未配置风控服务", null);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), null);
        }

        var now = DateTimeOffset.UtcNow;
        var created = await _caseStore.CreateCaseAsync(id => new ModerationCase
        {
            CaseId = id,
            GuildId = guildId,
            TargetUserId = targetUserId,
            TargetDisplayName = targetDisplayName,
            IsOpViolation = applyOpThreadPenalty,
            Source = ModerationCaseSource.ManualCommand,
            Status = ModerationCaseStatus.PendingReview,
            CreatedAt = now,
            LastUpdatedAt = now,
            PendingReviewSince = now,
            TriggeredRules = [ModerationRuleKind.ManualAntiEvasion],
            TriggerSummary = reason.Trim(),
            TriggerSummaries =
            [
                new RuleTriggerSummary { Rule = ModerationRuleKind.ManualAntiEvasion, Summary = reason.Trim() },
            ],
            InvolvedThreadIds = involvedThreadIds.Distinct().ToList(),
            ReviewChannelId = guildConfig.ReviewChannelId,
            AuditLogChannelId = guildConfig.AuditLogChannelId,
            PublicityChannelId = guildConfig.PublicityChannelId,
            AppealChannelId = guildConfig.AppealChannelId,
            OperationLogs =
            [
                new CaseOperationLog
                {
                    Timestamp = now,
                    ActorId = actorId,
                    Action = "发起手动处罚",
                    Detail = $"通过 /风控 处罚 发起第 {tier} 档处罚",
                },
            ],
        });

        var result = await _executor.ExecuteCaseAsync(
            created.CaseId,
            new CaseExecutionInput
            {
                Tier = tier,
                ApplyOpThreadPenalty = applyOpThreadPenalty,
                EffectiveReason = reason.Trim(),
                DmNoticeReason = reason.Trim(),
                CustomTimeoutMinutes = customTimeoutMinutes,
                DisableTimeout = disableTimeout,
                CustomThreadAction = customThreadAction,
                CustomThreadDurationMinutes = customThreadDurationMinutes,
                CustomThreadPermanent = customThreadPermanent,
                PublicityChannelId = guildConfig.PublicityChannelId,
                AppealChannelId = guildConfig.AppealChannelId,
                CleanResetDays = guildConfig.Thresholds.CleanResetDays,
            },
            actorId,
            cancellationToken);

        if (result.Case is not null)
        {
            await PostOrSyncTerminalCardsAsync(result.Case, guildConfig, cancellationToken);
        }

        return result;
    }

    /// <summary><c>/风控 撤销</c>：软撤销账本记录、可选解除禁言、并原地把关联单据卡片流转到 Revoked。</summary>
    public async Task<(bool Success, string? Error, ViolationRecord? Record, string? TimeoutNote)> RevokeRecordAsync(
        ulong guildId,
        int recordId,
        ulong actorId,
        string reason,
        bool removeTimeout,
        CancellationToken cancellationToken)
    {
        if (!_configLoader.Value.GuildConfigs.TryGetValue(guildId, out var guildConfig))
        {
            return (false, "当前服务器尚未配置风控服务", null, null);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), null, null);
        }

        var now = DateTimeOffset.UtcNow;
        var (success, error, record) = await _ledger.RevokeRecordAsync(guildId, recordId, actorId, reason.Trim(), now);
        if (!success || record is null)
        {
            return (false, error, record, null);
        }

        string? timeoutNote = null;
        if (removeTimeout)
        {
            var (unmuted, unmuteErr) = await _discordGateway.RemoveTimeoutAsync(
                guildId,
                record.UserId,
                $"[{ViolationRecord.FormatId(recordId)}] 撤销违规记录: {reason.Trim()}",
                cancellationToken);
            timeoutNote = unmuted ? "已同步解除 Discord 禁言" : $"解除禁言失败: {unmuteErr}";
        }

        var linkedCase = record.CaseId is { } linkedCaseId
            ? _caseStore.GetCase(linkedCaseId)
            : _caseStore.FindCaseByLedgerRecordId(guildId, recordId);
        if (linkedCase is not null && linkedCase.GuildId != guildId)
        {
            linkedCase = null;
        }

        string? scriptRevokeNote = null;
        if (_scriptPenalties is not null)
        {
            var (foundScript, scriptRecord) = await _scriptPenalties.RevokeByLedgerRecordIdAsync(
                guildId, recordId, actorId, reason.Trim(), now);
            if (!foundScript && linkedCase?.Execution?.ScriptPenaltyRecordId is { } spId)
            {
                (_, scriptRecord) = await _scriptPenalties.RevokeByRecordIdAsync(
                    guildId, spId, actorId, reason.Trim(), now);
            }

            if (scriptRecord is not null)
            {
                scriptRevokeNote = $"已同步撤销脚本档案 {ScriptPenaltyRecord.FormatId(scriptRecord.RecordId)}";
            }
        }

        if (linkedCase is not null)
        {
            using var caseLock = await _caseStore.AcquireCaseLockAsync(linkedCase.CaseId, cancellationToken);
            var extraNotes = new List<string>(2);
            if (timeoutNote is not null)
            {
                extraNotes.Add(timeoutNote);
            }

            if (scriptRevokeNote is not null)
            {
                extraNotes.Add(scriptRevokeNote);
            }

            var extraSuffix = extraNotes.Count == 0 ? string.Empty : $"（{string.Join("；", extraNotes)}）";
            var updatedCase = await _caseStore.UpdateCaseAsync(linkedCase.CaseId, c =>
            {
                c.Status = ModerationCaseStatus.Revoked;
                c.OperationLogs.Add(new CaseOperationLog
                {
                    Timestamp = now,
                    ActorId = actorId,
                    Action = "撤销记录",
                    Detail = $"撤销 {ViolationRecord.FormatId(recordId)}：{reason.Trim()}{extraSuffix}",
                });
            });

            if (updatedCase is not null)
            {
                await SyncCaseCardsAsync(updatedCase, guildConfig, cancellationToken);
            }
        }

        var combinedNote = (timeoutNote, scriptRevokeNote) switch
        {
            (not null, not null) => $"{timeoutNote}；{scriptRevokeNote}",
            (not null, null) => timeoutNote,
            (null, not null) => scriptRevokeNote,
            _ => null,
        };

        _audit.Info(
            "撤销违规记录: RecordId={RecordId}, GuildId={GuildId}, TargetUserId={TargetUserId}, ActorId={ActorId}, LinkedCase={Case}, RemoveTimeout={RemoveTimeout}, ScriptRevoke={ScriptRevoke}, Reason={Reason}",
            ViolationRecord.FormatId(recordId), guildId, record.UserId, actorId, linkedCase?.ToString() ?? "无", removeTimeout, scriptRevokeNote ?? "无", reason.Trim());

        return (true, null, record, combinedNote);
    }

    /// <summary><c>/风控 清零</c>：软清零用户活跃违规计数。</summary>
    public async Task<(bool Accepted, string? Error, UserLedgerReset? Reset)> ResetUserLedgerAsync(
        ulong guildId,
        ulong userId,
        ulong actorId,
        string reason)
    {
        if (!_configLoader.Value.GuildConfigs.TryGetValue(guildId, out var guildConfig))
        {
            return (false, "当前服务器尚未配置风控服务", null);
        }

        if (!guildConfig.Mode.AllowsWriteActions())
        {
            return (false, guildConfig.Mode.GetBlockedActionMessage(), null);
        }

        var trimmed = reason.Trim();
        var reset = await _ledger.ResetUserStreakAsync(guildId, userId, actorId, trimmed, DateTimeOffset.UtcNow);
        _audit.Info(
            "手工清零违规计数: GuildId={GuildId}, TargetUserId={TargetUserId}, ActorId={ActorId}, Reason={Reason}",
            guildId, userId, actorId, trimmed);
        return (true, null, reset);
    }

    #endregion

    #region 触发入队、合并与后台 Worker

    internal bool ShouldSuppressByCooldown(DetectionTrigger trigger) =>
        trigger.MatchedRules.All(rule =>
            _dismissCooldowns.TryGetValue((trigger.GuildId, trigger.UserId, rule), out var until)
            && until > trigger.DetectedAt);

    internal async Task<bool> ProcessTriggerForTestAsync(DetectionTrigger trigger, CancellationToken cancellationToken)
    {
        if (ShouldSuppressByCooldown(trigger))
        {
            return false;
        }

        return await ProcessSingleTriggerAsync(trigger, cancellationToken);
    }

    internal void EnqueueTriggerForTest(DetectionTrigger trigger) => EnqueueOrMergeTrigger(trigger);

    internal bool HasPendingDispatchForTest(ulong guildId, ulong userId)
    {
        lock (_dispatchLock)
        {
            var key = (guildId, userId);
            return _inFlightUsers.Contains(key)
                   || (_deferredQueues.TryGetValue(key, out var queue) && queue.Count > 0);
        }
    }

    private void EnqueueOrMergeTrigger(DetectionTrigger trigger)
    {
        var key = (trigger.GuildId, trigger.UserId);

        // 1. 若刚被 AI 放行且在 10 分钟冷却期内（且无新规则类型），直接跳过防刷屏
        if (ShouldSuppressByCooldown(trigger))
        {
            return;
        }

        // 2. 使用短临界区锁同步维护在途集合与待办队列，避免 Worker 完成瞬间丢失触发或滞留。
        lock (_dispatchLock)
        {
            if (_inFlightUsers.Contains(key))
            {
                if (!_deferredQueues.TryGetValue(key, out var queue))
                {
                    queue = new Queue<DetectionTrigger>();
                    _deferredQueues[key] = queue;
                }

                if (queue.Count >= MaxDeferredTriggersPerUser)
                {
                    queue.Dequeue();
                    _logger.Warning("同用户暂存触发已达上限 {Limit}，丢弃最早一条: GuildId={GuildId}, UserId={UserId}",
                        MaxDeferredTriggersPerUser, trigger.GuildId, trigger.UserId);
                }

                queue.Enqueue(trigger);
                return;
            }

            _inFlightUsers.Add(key);
            if (!_triageChannel.Writer.TryWrite(trigger))
            {
                _inFlightUsers.Remove(key);
                _logger.Warning("AI 预审队列已满或已关闭，本次触发未入队: GuildId={GuildId}, UserId={UserId}, Rules={Rules}",
                    trigger.GuildId, trigger.UserId, string.Join(',', trigger.MatchedRules));
                if (Volatile.Read(ref _started) != 0)
                {
                    _healthReporter.ReportIncident(
                        "Workflow",
                        IncidentSeverity.Error,
                        "AI 预审队列已满，触发被丢弃",
                        $"GuildId={trigger.GuildId}, UserId={trigger.UserId}, Rules={string.Join(',', trigger.MatchedRules)}",
                        "triage-queue-full");
                }
            }
            else
            {
                _healthReporter.ResolveIncidentIfActive(
                    "Workflow",
                    "triage-queue-full",
                    "AI 预审队列已恢复正常入队");
            }
        }
    }

    private async Task RunTriageWorkerAsync(int workerId, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var trigger in _triageChannel.Reader.ReadAllAsync(cancellationToken))
            {
                var key = (trigger.GuildId, trigger.UserId);
                try
                {
                    await ProcessSingleTriggerAsync(trigger, cancellationToken);
                    _healthReporter.ResolveIncidentIfActive(
                        "Workflow",
                        "triage-worker",
                        "AI 预审 Worker 已恢复正常");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "AI 预审 Worker-{WorkerId} 处理触发失败: GuildId={GuildId}, UserId={UserId}",
                        workerId, trigger.GuildId, trigger.UserId);
                    _healthReporter.ReportIncident(
                        "Workflow",
                        IncidentSeverity.Error,
                        $"AI 预审 Worker-{workerId} 处理触发异常",
                        $"GuildId={trigger.GuildId}, UserId={trigger.UserId} ({ex.GetType().Name}): {ex.Message}",
                        "triage-worker");
                }
                finally
                {
                    CompleteInFlightAndDispatchNext(key);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void CompleteInFlightAndDispatchNext((ulong GuildId, ulong UserId) key)
    {
        lock (_dispatchLock)
        {
            if (_deferredQueues.TryGetValue(key, out var queue))
            {
                while (queue.Count > 0)
                {
                    var next = queue.Dequeue();
                    if (ShouldSuppressByCooldown(next))
                    {
                        continue;
                    }

                    if (_triageChannel.Writer.TryWrite(next))
                    {
                        _healthReporter.ResolveIncidentIfActive(
                            "Workflow",
                            "triage-queue-full",
                            "AI 预审队列已恢复正常入队");
                        if (queue.Count == 0)
                        {
                            _deferredQueues.Remove(key);
                        }

                        // 保持 _inFlightUsers 占用，确保同一用户严格串行出队。
                        return;
                    }

                    _logger.Warning("AI 预审队列已满或已关闭，暂存触发重新回队失败: GuildId={GuildId}, UserId={UserId}, Rules={Rules}",
                        next.GuildId, next.UserId, string.Join(',', next.MatchedRules));
                    if (Volatile.Read(ref _started) != 0)
                    {
                        _healthReporter.ReportIncident(
                            "Workflow",
                            IncidentSeverity.Error,
                            "AI 预审队列已满，触发被丢弃",
                            $"GuildId={next.GuildId}, UserId={next.UserId}, Rules={string.Join(',', next.MatchedRules)}",
                            "triage-queue-full");
                    }
                    break;
                }

                if (queue.Count == 0)
                {
                    _deferredQueues.Remove(key);
                }
            }

            _inFlightUsers.Remove(key);
        }
    }

    private async Task<bool> ProcessSingleTriggerAsync(DetectionTrigger trigger, CancellationToken cancellationToken)
    {
        if (!_configLoader.Value.GuildConfigs.TryGetValue(trigger.GuildId, out var guildConfig))
        {
            return false;
        }

        if (!guildConfig.Mode.AllowsDetection())
        {
            _logger.Info(
                "服务器处于 {Mode} 模式，丢弃风控触发: GuildId={GuildId}, UserId={UserId}, Rules={Rules}",
                guildConfig.Mode, trigger.GuildId, trigger.UserId, string.Join(',', trigger.MatchedRules));
            return false;
        }

        var userGate = _userGates.GetOrAdd((trigger.GuildId, trigger.UserId), static _ => new SemaphoreSlim(1, 1));
        await userGate.WaitAsync(cancellationToken);
        try
        {
            // 若等待锁期间已切换为只读模式，立即丢弃不再调 AI 或刷新卡片。
            if (!_configLoader.Value.GuildConfigs.TryGetValue(trigger.GuildId, out guildConfig)
                || !guildConfig.Mode.AllowsDetection())
            {
                return false;
            }

            // 若该用户已有 PendingReview 待审单 -> 直接合并新证据并原地刷新卡片，不重复调 AI 也不刷屏！
            var existingPending = _caseStore.FindPendingCase(trigger.GuildId, trigger.UserId);
            if (existingPending is not null)
            {
                await MergeIntoPendingCaseAsync(existingPending.CaseId, trigger, guildConfig, cancellationToken);
                return true;
            }

            // 已处理单据（自动/人工执行、部分失败、管理误报忽略）后短时间内，同一连续事件的后续消息仍带相同证据：合并回原单
            var recentMergeable = _caseStore.FindRecentMergeableCases(
                    trigger.GuildId,
                    trigger.UserId,
                    DateTimeOffset.UtcNow - RecentCaseMergeWindow)
                .FirstOrDefault(c => IsRelatedToRecentCase(c, trigger));
            if (recentMergeable is not null)
            {
                await MergeTriggerIntoCaseAsync(
                    recentMergeable.CaseId,
                    trigger,
                    guildConfig,
                    c => recentMergeable.Status == ModerationCaseStatus.DismissedByStaff
                        ? c.Status == ModerationCaseStatus.DismissedByStaff
                        : c.Status is ModerationCaseStatus.Executed or ModerationCaseStatus.PartialFailed,
                    "合并同事件证据",
                    cancellationToken);
                return true;
            }

            // 走 AI 预审 Agent（内部已保证故障降级转人工，永不抛业务异常）
            var outcome = await _triageService.EvaluateAsync(
                trigger,
                guildConfig.Thresholds.CleanResetDays,
                cancellationToken,
                newThreadMaxAgeDays: guildConfig.Thresholds.NewThreadMaxAgeDays,
                burstMergeMinutes: guildConfig.Thresholds.BurstMergeMinutes);

            var snapshots = _triageService.BuildEvidenceSnapshots(trigger.GuildId, outcome.VerifiedEvidenceMessageIds);
            var now = DateTimeOffset.UtcNow;

            if (!outcome.ShouldEscalate)
            {
                // AI 判定放行：记入冷却并仅发灰卡到 AuditLogChannelId（附人工捞回按钮）
                foreach (var rule in trigger.MatchedRules)
                {
                    _dismissCooldowns[(trigger.GuildId, trigger.UserId, rule)] = now + AiDismissCooldown;
                }

                var dismissedCase = await _caseStore.CreateCaseAsync(id => new ModerationCase
                {
                    CaseId = id,
                    GuildId = trigger.GuildId,
                    TargetUserId = trigger.UserId,
                    TargetDisplayName = trigger.UserDisplayName,
                    IsOpViolation = trigger.IsOpViolation,
                    Source = ModerationCaseSource.AutoDetected,
                    Status = ModerationCaseStatus.DismissedByAi,
                    CreatedAt = now,
                    LastUpdatedAt = now,
                    TriggeredRules = trigger.MatchedRules.ToList(),
                    TriggerSummary = trigger.Summary,
                    TriggerSummaries = CreateTriggerSummaries(trigger.MatchedRules, trigger.Summary),
                    InvolvedThreadIds = outcome.VerifiedThreadIds.ToList(),
                    EvidenceSnapshots = snapshots,
                    Triage = outcome.Snapshot,
                    ReviewChannelId = guildConfig.ReviewChannelId,
                    AuditLogChannelId = guildConfig.AuditLogChannelId,
                    OperationLogs =
                    [
                        new CaseOperationLog
                        {
                            Timestamp = now,
                            ActorId = 0,
                            Action = "AI 预审无需人工审批",
                            Detail = TriageTextSanitizer.ToPlainText(outcome.Snapshot.Summary, 160),
                        },
                    ],
                });

                if (guildConfig.AuditLogChannelId != 0)
                {
                    var greyCard = ModerationCardBuilder.BuildAiDismissedLogCard(dismissedCase);
                    var (logMsgId, _) = await _discordGateway.SendCardAsync(guildConfig.AuditLogChannelId, greyCard, cancellationToken);
                    if (logMsgId != 0)
                    {
                        dismissedCase = (await _caseStore.UpdateCaseAsync(dismissedCase.CaseId, c => c.AuditLogMessageId = logMsgId))!;
                    }
                }

                // 在管理审批频道同步发一条极简跳转短卡片（避免同频道双发）
                if (guildConfig.ReviewChannelId != 0 && guildConfig.ReviewChannelId != guildConfig.AuditLogChannelId)
                {
                    var noticeCard = ModerationCardBuilder.BuildReviewDismissNoticeCard(dismissedCase);
                    var (noticeMsgId, _) = await _discordGateway.SendCardAsync(guildConfig.ReviewChannelId, noticeCard, cancellationToken);
                    if (noticeMsgId != 0)
                    {
                        await _caseStore.UpdateCaseAsync(dismissedCase.CaseId, c => c.ReviewDismissNoticeMessageId = noticeMsgId);
                    }
                }

                _audit.Info(
                    "AI 预审判定无需人工审批并自动留档: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, Rules={Rules}, Confidence={Confidence}",
                    dismissedCase, trigger.GuildId, trigger.UserId, string.Join(',', trigger.MatchedRules), outcome.Snapshot.Confidence);

                return true;
            }

            // AI 判定上报（或降级 / Low 置信度强制升级）
            var userStatus = _ledger.GetUserStatus(
                trigger.GuildId,
                trigger.UserId,
                guildConfig.Thresholds.CleanResetDays,
                now);

            // 前 3 次提醒档 + 非脚本 + Active 模式 + 开关开启（MAGI 3:0 支持 High/Medium，单审需 High）：自动发送提醒并记账
            if (ShouldAutoNotify(guildConfig, trigger, outcome, userStatus))
            {
                var autoTier = userStatus.RecommendedTier;
                var autoCase = await _caseStore.CreateCaseAsync(id => BuildPendingCase(
                    id,
                    trigger,
                    outcome,
                    snapshots,
                    guildConfig,
                    now,
                    "AI 预审上报",
                    TriageTextSanitizer.ToPlainText(outcome.Snapshot.Summary, 160)));

                var autoResult = await _executor.ExecuteCaseAsync(
                    autoCase.CaseId,
                    new CaseExecutionInput
                    {
                        Tier = autoTier,
                        ApplyOpThreadPenalty = false,
                        EffectiveReason = BuildDefaultEffectiveReason(autoCase),
                        DmNoticeReason = null,
                        AutoExecuted = true,
                        PublicityChannelId = guildConfig.PublicityChannelId,
                        AppealChannelId = guildConfig.AppealChannelId,
                        CleanResetDays = guildConfig.Thresholds.CleanResetDays,
                    },
                    actorId: 0,
                    cancellationToken);

                var finalCase = autoResult.Case ?? _caseStore.GetCase(autoCase.CaseId) ?? autoCase;
                if (!autoResult.Accepted)
                {
                    _logger.Error("自动提醒第 {Tier} 档未被接受: Case={Case}, Error={Error}", autoTier, autoCase, autoResult.Error);
                    _healthReporter.ReportIncident(
                        "Workflow",
                        IncidentSeverity.Warning,
                        "自动温和提醒执行被状态机拒绝",
                        $"Case={autoCase}, Tier={autoTier}, Error={autoResult.Error ?? "unknown"}",
                        $"auto-notify:{trigger.GuildId}");
                }

                await PostOrSyncTerminalCardsAsync(finalCase, guildConfig, cancellationToken);
                _audit.Info(
                    "系统自动发送提醒: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, Tier={Tier}, Status={Status}, LedgerRecord={RecordId}",
                    finalCase,
                    trigger.GuildId,
                    trigger.UserId,
                    autoTier,
                    finalCase.Status,
                    finalCase.Execution?.LedgerRecordId);
                return true;
            }

            // 其余情况：创建 PendingReview 单据并推送审单卡片
            var pendingCase = await _caseStore.CreateCaseAsync(id => BuildPendingCase(
                id,
                trigger,
                outcome,
                snapshots,
                guildConfig,
                now,
                outcome.Snapshot.AiFallback ? "规则触发（AI 降级转审）" : "AI 预审上报",
                TriageTextSanitizer.ToPlainText(outcome.Snapshot.Summary, 160)));

            var scriptStatus = _scriptPenalties?.GetUserStatus(pendingCase.GuildId, pendingCase.TargetUserId);
            var reviewCard = ModerationCardBuilder.BuildReviewCard(pendingCase, userStatus, scriptStatus, guildConfig.ReviewTimeoutMinutes);
            var (reviewMsgId, reviewErr) = await _discordGateway.SendCardAsync(
                guildConfig.ReviewChannelId, reviewCard, cancellationToken);

            if (reviewMsgId != 0)
            {
                _healthReporter.ResolveIncidentIfActive(
                    "Discord",
                    $"review-card-send:{pendingCase.GuildId}",
                    "待审卡片发送已恢复正常");
                pendingCase = (await _caseStore.UpdateCaseAsync(pendingCase.CaseId, c => c.ReviewMessageId = reviewMsgId))!;
            }
            else
            {
                _logger.Error("发送待审卡片失败: Case={Case}, ChannelId={ChannelId}, Error={Error}",
                    pendingCase, guildConfig.ReviewChannelId, reviewErr ?? "unknown");
                _healthReporter.ReportIncident(
                    "Discord",
                    IncidentSeverity.Error,
                    "发送管理待审卡片失败",
                    $"Case={pendingCase}, ChannelId={guildConfig.ReviewChannelId}, Error={reviewErr ?? "unknown"}",
                    $"review-card-send:{pendingCase.GuildId}");
            }

            // 若日志频道与审批频道分离，同步在日志频道发状态追踪卡
            if (guildConfig.AuditLogChannelId != 0 && guildConfig.AuditLogChannelId != guildConfig.ReviewChannelId)
            {
                var statusCard = ModerationCardBuilder.BuildAuditStatusCard(pendingCase);
                var (auditMsgId, _) = await _discordGateway.SendCardAsync(guildConfig.AuditLogChannelId, statusCard, cancellationToken);
                if (auditMsgId != 0)
                {
                    await _caseStore.UpdateCaseAsync(pendingCase.CaseId, c => c.AuditLogMessageId = auditMsgId);
                }
            }

            _audit.Info(
                "风控单据转人工审批: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, Rules={Rules}, AiFallback={AiFallback}, Confidence={Confidence}, Threads={ThreadCount}",
                pendingCase,
                trigger.GuildId,
                trigger.UserId,
                string.Join(',', trigger.MatchedRules),
                outcome.Snapshot.AiFallback,
                outcome.Snapshot.Confidence,
                pendingCase.InvolvedThreadIds.Count);
            return true;
        }
        finally
        {
            userGate.Release();
        }
    }

    private static bool IsRelatedToRecentCase(ModerationCase recentCase, DetectionTrigger trigger)
    {
        // 新命中脚本侦测且原单不含脚本规则时，不允许吞并，必须独立开单人工复核。
        if (trigger.MatchedRules.Contains(ModerationRuleKind.ScriptPatternSuspected)
            && !recentCase.TriggeredRules.Contains(ModerationRuleKind.ScriptPatternSuspected))
        {
            return false;
        }

        // 若原单已执行 OP 帖子处罚，且新触发带入了未处理过的新涉事帖，则独立开单避免漏归档/漏锁帖。
        if (recentCase.Status == ModerationCaseStatus.Executed
            && recentCase.Execution is { ApplyOpThreadPenalty: true, ThreadSteps.Count: > 0 })
        {
            var handledThreads = recentCase.InvolvedThreadIds.ToHashSet();
            if (trigger.InvolvedThreadIds.Any(tid => !handledThreads.Contains(tid)))
            {
                return false;
            }
        }

        var existingIds = recentCase.EvidenceSnapshots.Select(e => e.MessageId).ToHashSet();
        return trigger.EvidenceMessageIds.Any(existingIds.Contains);
    }

    private async Task MergeIntoPendingCaseAsync(
        int caseId,
        DetectionTrigger trigger,
        GuildConfig guildConfig,
        CancellationToken cancellationToken) =>
        await MergeTriggerIntoCaseAsync(
            caseId,
            trigger,
            guildConfig,
            c => c.Status == ModerationCaseStatus.PendingReview,
            "合并新触发证据",
            cancellationToken);

    private async Task MergeTriggerIntoCaseAsync(
        int caseId,
        DetectionTrigger trigger,
        GuildConfig guildConfig,
        Func<ModerationCase, bool> canMerge,
        string logAction,
        CancellationToken cancellationToken)
    {
        using var caseLock = await _caseStore.AcquireCaseLockAsync(caseId, cancellationToken);
        var newSnapshots = _triageService.BuildEvidenceSnapshots(trigger.GuildId, trigger.EvidenceMessageIds);

        var updated = await _caseStore.UpdateCaseAsync(caseId, c =>
        {
            if (!canMerge(c))
            {
                return;
            }

            var mergeTime = DateTimeOffset.UtcNow;
            c.IsOpViolation = c.IsOpViolation || trigger.IsOpViolation;
            foreach (var rule in trigger.MatchedRules)
            {
                if (!c.TriggeredRules.Contains(rule))
                {
                    c.TriggeredRules.Add(rule);
                }
            }

            foreach (var tid in trigger.InvolvedThreadIds)
            {
                if (!c.InvolvedThreadIds.Contains(tid))
                {
                    c.InvolvedThreadIds.Add(tid);
                }
            }

            var existingMsgIds = c.EvidenceSnapshots.Select(e => e.MessageId).ToHashSet();
            var addedCount = 0;
            foreach (var snap in newSnapshots)
            {
                if (existingMsgIds.Add(snap.MessageId))
                {
                    c.EvidenceSnapshots.Add(snap);
                    addedCount++;
                }
            }

            MergeTriggerSummaryIntoCase(c, trigger);
            AppendEvidenceMergeLog(c, mergeTime, addedCount, logAction);
        });

        if (updated is not null)
        {
            await SyncCaseCardsAsync(updated, guildConfig, cancellationToken);
        }
    }

    /// <summary>扫描并自动关闭超过服务器配置待审时长的 <see cref="ModerationCaseStatus.PendingReview"/> 单据（固定计时、不自动续期）。</summary>
    public async Task<int> ExpirePendingReviewCasesAsync(
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        var timestamp = now ?? DateTimeOffset.UtcNow;
        var expiredCount = 0;

        foreach (var candidate in _caseStore.GetActivePendingCases())
        {
            if (!_configLoader.Value.GuildConfigs.TryGetValue(candidate.GuildId, out var guildConfig)
                || guildConfig.ReviewTimeoutMinutes <= 0)
            {
                continue;
            }

            if (timestamp < candidate.GetPendingReviewStartTime().AddMinutes(guildConfig.ReviewTimeoutMinutes))
            {
                continue;
            }

            using var caseLock = await _caseStore.AcquireCaseLockAsync(candidate.CaseId, cancellationToken);
            var current = _caseStore.GetCase(candidate.CaseId);
            if (current is null || current.Status != ModerationCaseStatus.PendingReview)
            {
                continue;
            }

            if (!_configLoader.Value.GuildConfigs.TryGetValue(current.GuildId, out guildConfig)
                || guildConfig.ReviewTimeoutMinutes <= 0)
            {
                continue;
            }

            var timeoutMinutes = guildConfig.ReviewTimeoutMinutes;
            var pendingSince = current.GetPendingReviewStartTime();
            if (timestamp < pendingSince.AddMinutes(timeoutMinutes))
            {
                continue;
            }

            var updated = await _caseStore.UpdateCaseAsync(candidate.CaseId, c =>
            {
                c.Status = ModerationCaseStatus.Expired;
                c.ClosedAt ??= timestamp;
                c.OperationLogs.Add(new CaseOperationLog
                {
                    Timestamp = timestamp,
                    ActorId = 0,
                    Action = "超时自动关闭",
                    Detail = $"待审超过 {PunishmentTierTable.FormatMinutes(timeoutMinutes)} 无人处理，系统自动关闭，未计入账本",
                });
            });

            if (updated is null)
            {
                continue;
            }

            expiredCount++;
            _audit.Info(
                "风控待审单据超时自动关闭: Case={Case}, GuildId={GuildId}, TargetUserId={TargetUserId}, TimeoutMinutes={TimeoutMinutes}, PendingSince={PendingSince}",
                updated, updated.GuildId, updated.TargetUserId, timeoutMinutes, pendingSince);

            try
            {
                await SyncCaseCardsAsync(updated, guildConfig, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "超时关闭单据后同步卡片失败（单据已落盘为 Expired）: Case={Case}", updated);
            }
        }

        return expiredCount;
    }

    /// <summary>执行一次过期消息缓存、AI 放行冷却清理与超时待审单据关闭（由 <c>CacheMaintenanceJob</c> 定时调度）。</summary>
    public async Task<(int PrunedMessages, int RemovedCooldowns, int ExpiredCases)> RunCacheMaintenanceOnceAsync(
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        var timestamp = now ?? DateTimeOffset.UtcNow;
        var prunedMessages = _cache.Prune(timestamp);
        await _cache.SaveAndFlushAsync();

        var removedCooldowns = 0;
        foreach (var (key, until) in _dismissCooldowns.ToArray())
        {
            if (until <= timestamp && _dismissCooldowns.TryRemove(key, out _))
            {
                removedCooldowns++;
            }
        }

        var expiredCases = await ExpirePendingReviewCasesAsync(timestamp, cancellationToken);
        return (prunedMessages, removedCooldowns, expiredCases);
    }

    #endregion

    #region 卡片同步与辅助

    private async Task SyncCaseCardsAsync(
        ModerationCase modCase,
        GuildConfig guildConfig,
        CancellationToken cancellationToken)
    {
        var userStatus = _ledger.GetUserStatus(
            modCase.GuildId,
            modCase.TargetUserId,
            guildConfig.Thresholds.CleanResetDays,
            DateTimeOffset.UtcNow);
        var scriptStatus = _scriptPenalties?.GetUserStatus(modCase.GuildId, modCase.TargetUserId);

        if (modCase.ReviewChannelId != 0 && modCase.ReviewMessageId != 0)
        {
            var reviewCard = ModerationCardBuilder.BuildReviewCard(modCase, userStatus, scriptStatus, guildConfig.ReviewTimeoutMinutes);
            await _discordGateway.EditCardAsync(modCase.ReviewChannelId, modCase.ReviewMessageId, reviewCard, cancellationToken);
        }

        if (modCase.AuditLogChannelId != 0
            && modCase.AuditLogMessageId != 0
            && modCase.AuditLogChannelId != modCase.ReviewChannelId)
        {
            var statusCard = ModerationCardBuilder.BuildAuditStatusCard(modCase);
            await _discordGateway.EditCardAsync(modCase.AuditLogChannelId, modCase.AuditLogMessageId, statusCard, cancellationToken);
        }
    }

    private async Task PostOrSyncTerminalCardsAsync(
        ModerationCase modCase,
        GuildConfig guildConfig,
        CancellationToken cancellationToken)
    {
        var userStatus = _ledger.GetUserStatus(
            modCase.GuildId,
            modCase.TargetUserId,
            guildConfig.Thresholds.CleanResetDays,
            DateTimeOffset.UtcNow);
        var scriptStatus = _scriptPenalties?.GetUserStatus(modCase.GuildId, modCase.TargetUserId);

        if (modCase.ReviewChannelId != 0 && modCase.ReviewMessageId == 0)
        {
            var reviewCard = ModerationCardBuilder.BuildReviewCard(modCase, userStatus, scriptStatus, guildConfig.ReviewTimeoutMinutes);
            var (reviewMsgId, reviewErr) = await _discordGateway.SendCardAsync(modCase.ReviewChannelId, reviewCard, cancellationToken);
            if (reviewMsgId != 0)
            {
                _healthReporter.ResolveIncidentIfActive(
                    "Discord",
                    $"review-card-send:{modCase.GuildId}",
                    "待审卡片发送已恢复正常");
                modCase = (await _caseStore.UpdateCaseAsync(modCase.CaseId, c => c.ReviewMessageId = reviewMsgId))!;
            }
            else
            {
                _logger.Error("发送终态待审卡片失败: Case={Case}, ChannelId={ChannelId}, Error={Error}",
                    modCase, modCase.ReviewChannelId, reviewErr ?? "unknown");
                _healthReporter.ReportIncident(
                    "Discord",
                    IncidentSeverity.Error,
                    "发送管理待审卡片失败",
                    $"Case={modCase}, ChannelId={modCase.ReviewChannelId}, Error={reviewErr ?? "unknown"}",
                    $"review-card-send:{modCase.GuildId}");
            }
        }

        if (modCase.AuditLogChannelId != 0
            && modCase.AuditLogChannelId != modCase.ReviewChannelId
            && modCase.AuditLogMessageId == 0)
        {
            var statusCard = ModerationCardBuilder.BuildAuditStatusCard(modCase);
            var (auditMsgId, _) = await _discordGateway.SendCardAsync(modCase.AuditLogChannelId, statusCard, cancellationToken);
            if (auditMsgId != 0)
            {
                await _caseStore.UpdateCaseAsync(modCase.CaseId, c => c.AuditLogMessageId = auditMsgId);
            }
        }
    }

    private static bool IsExemptUser(SocketGuildUser? member, GuildConfig guildConfig)
    {
        if (member is null)
        {
            return false;
        }

        foreach (var role in member.Roles)
        {
            if (guildConfig.StaffRoleIds.Contains(role.Id) || guildConfig.ExemptRoleIds.Contains(role.Id))
            {
                return true;
            }
        }

        return false;
    }

    private int ResolveRecommendedTier(ModerationCase modCase, UserViolationStatus userStatus) =>
        PunishmentTierTable.ResolveRecommendedTier(
            modCase,
            userStatus,
            _scriptPenalties?.GetUserStatus(modCase.GuildId, modCase.TargetUserId));

    private static bool ShouldAutoNotify(
        GuildConfig guildConfig,
        DetectionTrigger trigger,
        TriageOutcome outcome,
        UserViolationStatus userStatus) =>
        guildConfig.AutoNotify
        && guildConfig.Mode.AllowsWriteActions()
        && !trigger.MatchedRules.Contains(ModerationRuleKind.ScriptPatternSuspected)
        && outcome.Snapshot is
        {
            AiFallback: false,
            Decision: TriageDecision.Escalate,
            EscalatedDueToLowConfidence: false,
            ScriptSuspected: false,
        }
        && (outcome.Snapshot.Council is { IsUnanimousEscalate: true }
            ? outcome.Snapshot.Confidence is TriageConfidence.High or TriageConfidence.Medium
            : outcome.Snapshot.Council is null && outcome.Snapshot.Confidence == TriageConfidence.High)
        && userStatus.ActiveStreakCount < PunishmentTierTable.ReminderOnlyMaxTier
        && userStatus.RecommendedTier <= PunishmentTierTable.ReminderOnlyMaxTier;

    private static ModerationCase BuildPendingCase(
        int id,
        DetectionTrigger trigger,
        TriageOutcome outcome,
        List<EvidenceSnapshot> snapshots,
        GuildConfig guildConfig,
        DateTimeOffset now,
        string initialLogAction,
        string initialLogDetail) => new()
    {
        CaseId = id,
        GuildId = trigger.GuildId,
        TargetUserId = trigger.UserId,
        TargetDisplayName = trigger.UserDisplayName,
        IsOpViolation = trigger.IsOpViolation,
        Source = ModerationCaseSource.AutoDetected,
        Status = ModerationCaseStatus.PendingReview,
        CreatedAt = now,
        LastUpdatedAt = now,
        PendingReviewSince = now,
        TriggeredRules = trigger.MatchedRules.ToList(),
        TriggerSummary = trigger.Summary,
        TriggerSummaries = CreateTriggerSummaries(trigger.MatchedRules, trigger.Summary),
        InvolvedThreadIds = outcome.VerifiedThreadIds.ToList(),
        EvidenceSnapshots = snapshots,
        Triage = outcome.Snapshot,
        ReviewChannelId = guildConfig.ReviewChannelId,
        AuditLogChannelId = guildConfig.AuditLogChannelId,
        PublicityChannelId = guildConfig.PublicityChannelId,
        AppealChannelId = guildConfig.AppealChannelId,
        OperationLogs =
        [
            new CaseOperationLog
            {
                Timestamp = now,
                ActorId = 0,
                Action = initialLogAction,
                Detail = initialLogDetail,
            },
        ],
    };

    private static List<RuleTriggerSummary> CreateTriggerSummaries(
        IReadOnlyList<ModerationRuleKind> rules,
        string summary) =>
        rules
            .Distinct()
            .Select(rule => new RuleTriggerSummary { Rule = rule, Summary = summary.Trim() })
            .ToList();

    private static void MergeTriggerSummaryIntoCase(ModerationCase modCase, DetectionTrigger trigger)
    {
        var incoming = trigger.Summary.Trim();
        foreach (var rule in trigger.MatchedRules.Distinct())
        {
            var existing = modCase.TriggerSummaries.FirstOrDefault(s => s.Rule == rule);
            if (existing is not null)
            {
                existing.Summary = incoming;
            }
            else
            {
                modCase.TriggerSummaries.Add(new RuleTriggerSummary { Rule = rule, Summary = incoming });
            }
        }

        var merged = string.Join(
            "；",
            modCase.TriggerSummaries
                .Select(s => s.Summary.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal));
        if (merged.Length > 0)
        {
            modCase.TriggerSummary = merged.Length <= 360 ? merged : merged[..360] + "…";
        }
    }

    private static void AppendEvidenceMergeLog(ModerationCase modCase, DateTimeOffset now, int addedCount, string action)
    {
        var detail = $"新增 {addedCount} 条证据，涉事帖子累计 {modCase.InvolvedThreadIds.Count} 个";
        var last = modCase.OperationLogs.LastOrDefault();
        if (last is not null
            && last.ActorId == 0
            && last.Action == action
            && now - last.Timestamp <= TimeSpan.FromHours(1))
        {
            modCase.OperationLogs[^1] = new CaseOperationLog
            {
                Timestamp = now,
                ActorId = 0,
                Action = last.Action,
                Detail = detail,
                RepeatCount = Math.Max(1, last.RepeatCount) + 1,
            };
            return;
        }

        modCase.OperationLogs.Add(new CaseOperationLog
        {
            Timestamp = now,
            ActorId = 0,
            Action = action,
            Detail = detail,
        });
    }

    private static string BuildDefaultEffectiveReason(ModerationCase modCase)
    {
        if (modCase.Triage is { AiFallback: false } triage && !string.IsNullOrWhiteSpace(triage.Summary))
        {
            var summary = TriageTextSanitizer.ToPlainText(triage.Summary, 200);
            if (summary.Length > 0)
            {
                return summary;
            }
        }

        var fallback = modCase.TriggerSummary.Trim();
        return fallback.Length <= 200 ? fallback : fallback[..200];
    }

    #endregion
}
