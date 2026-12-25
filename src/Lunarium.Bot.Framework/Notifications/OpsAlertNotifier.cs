using Discord;

using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.Framework.Notifications;

/// <summary>运维告警投递目标配置。</summary>
public sealed record OpsAlertTarget(
    ulong ChannelId,
    ulong PrimaryMaintainerId = 0,
    bool MentionMaintainerOnCritical = true,
    bool DirectMessageOnCritical = false);

/// <summary>运维告警去重与防风暴配置。</summary>
public sealed class OpsAlertOptions
{
    public TimeSpan DedupeWindow { get; init; } = TimeSpan.FromMinutes(10);
    public int MaxAlertsPerMinute { get; init; } = 5;
    public int MaxTrackedDedupeKeys { get; init; } = 256;
}

/// <summary>单次运维告警发送请求。</summary>
public sealed record OpsAlertRequest(
    OpsAlertCard Card,
    string? DedupeKey = null,
    bool BypassRateLimit = false);

/// <summary>运维告警投递结果。</summary>
public enum OpsAlertDeliveryOutcome
{
    Sent,
    SuppressedByDedupe,
    SuppressedByRateLimit,
    SkippedNoTarget,
    SkippedNotActiveRecovery,
    Failed
}

/// <summary>
/// 带 <c>DedupeKey</c> 冷却合并、严重度升级穿透、每分钟限流与恢复闭环的通用运维告警通知器。
/// </summary>
public interface IOpsAlertNotifier
{
    Task<OpsAlertDeliveryOutcome> SendAsync(
        OpsAlertRequest request,
        OpsAlertTarget? targetOverride = null,
        CancellationToken cancellationToken = default);

    bool IsDedupeKeyActive(string dedupeKey);
}

/// <inheritdoc cref="IOpsAlertNotifier"/>
public sealed class OpsAlertNotifier : IOpsAlertNotifier
{
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromSeconds(60);

    private readonly ILogger _logger;
    private readonly IDiscordNotificationSender _sender;
    private readonly Func<OpsAlertTarget> _defaultTargetProvider;
    private readonly OpsAlertOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DedupeState> _dedupeStates = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _recentSendTimes = new();

    public OpsAlertNotifier(
        ILogger logger,
        IDiscordNotificationSender sender,
        OpsAlertTarget defaultTarget,
        OpsAlertOptions? options = null,
        TimeProvider? timeProvider = null)
        : this(logger, sender, () => defaultTarget, options, timeProvider)
    {
    }

    public OpsAlertNotifier(
        ILogger logger,
        IDiscordNotificationSender sender,
        Func<OpsAlertTarget> defaultTargetProvider,
        OpsAlertOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(defaultTargetProvider);

        _logger = logger.ForContext("OpsAlertNotifier");
        _sender = sender;
        _defaultTargetProvider = defaultTargetProvider;
        _options = options ?? new OpsAlertOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsDedupeKeyActive(string dedupeKey)
    {
        if (string.IsNullOrWhiteSpace(dedupeKey))
        {
            return false;
        }

        var normalizedKey = dedupeKey.Trim();
        lock (_gate)
        {
            return _dedupeStates.TryGetValue(normalizedKey, out var state) && state.IsActive;
        }
    }

    public async Task<OpsAlertDeliveryOutcome> SendAsync(
        OpsAlertRequest request,
        OpsAlertTarget? targetOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Card);

        var target = targetOverride ?? _defaultTargetProvider();
        var card = request.Card;
        var isCritical = !card.IsRecovery && card.Severity == IncidentSeverity.Critical;
        var canSendDm = isCritical && target.DirectMessageOnCritical && target.PrimaryMaintainerId != 0;

        if (target.ChannelId == 0 && !canSendDm)
        {
            return OpsAlertDeliveryOutcome.SkippedNoTarget;
        }

        var normalizedKey = string.IsNullOrWhiteSpace(request.DedupeKey) ? null : request.DedupeKey.Trim();
        var now = _timeProvider.GetUtcNow();
        OpsAlertCard effectiveCard;

        lock (_gate)
        {
            if (card.IsRecovery)
            {
                if (normalizedKey is not null)
                {
                    if (!_dedupeStates.TryGetValue(normalizedKey, out var active) || !active.IsActive)
                    {
                        return OpsAlertDeliveryOutcome.SkippedNotActiveRecovery;
                    }

                    var downtime = card.DowntimeDuration ?? (now - active.FirstTriggeredAt);
                    if (downtime < TimeSpan.Zero)
                    {
                        downtime = TimeSpan.Zero;
                    }

                    var mergedSuppressed = Math.Max(card.SuppressedCount, active.SuppressedCount);
                    _dedupeStates.Remove(normalizedKey);
                    effectiveCard = card with
                    {
                        DowntimeDuration = downtime,
                        SuppressedCount = mergedSuppressed,
                    };
                }
                else
                {
                    effectiveCard = card;
                }
            }
            else
            {
                PruneStates(now, normalizedKey);

                DedupeState? existing = null;
                if (normalizedKey is not null && _dedupeStates.TryGetValue(normalizedKey, out existing))
                {
                    var withinCooldown = _options.DedupeWindow > TimeSpan.Zero
                        && now - existing.LastSentAt < _options.DedupeWindow;

                    // IncidentSeverity 数值越小越严重（Critical=0 < Error=1 < Warning=2 < Info=3）
                    var escalated = card.Severity < existing.LastSentSeverity;
                    if (withinCooldown && !escalated)
                    {
                        existing.SuppressedCount++;
                        return OpsAlertDeliveryOutcome.SuppressedByDedupe;
                    }
                }

                if (!request.BypassRateLimit)
                {
                    PruneRecentSendTimes(now);
                    var maxPerMinute = Math.Max(1, _options.MaxAlertsPerMinute);
                    if (_recentSendTimes.Count >= maxPerMinute)
                    {
                        if (existing is not null)
                        {
                            existing.SuppressedCount++;
                        }

                        _logger.Warning(
                            "运维告警触发每分钟限流保护（上限 {Limit}/min），已抑制: BotId={BotId}, Key={Key}, Title={Title}",
                            maxPerMinute,
                            card.BotId,
                            normalizedKey ?? "(none)",
                            card.Title);
                        return OpsAlertDeliveryOutcome.SuppressedByRateLimit;
                    }
                }

                _recentSendTimes.Enqueue(now);

                var carriedSuppressed = 0;
                if (existing is not null)
                {
                    carriedSuppressed = existing.SuppressedCount;
                    existing.LastSentSeverity = card.Severity;
                    existing.LastSentAt = now;
                    existing.SuppressedCount = 0;
                    existing.IsActive = true;
                }
                else if (normalizedKey is not null)
                {
                    _dedupeStates[normalizedKey] = new DedupeState
                    {
                        LastSentSeverity = card.Severity,
                        LastSentAt = now,
                        FirstTriggeredAt = now,
                        SuppressedCount = 0,
                        IsActive = true,
                    };
                }

                effectiveCard = carriedSuppressed > 0
                    ? card with { SuppressedCount = Math.Max(card.SuppressedCount, carriedSuppressed) }
                    : card;
            }
        }

        LogAlert(effectiveCard, normalizedKey);

        var channelSent = false;
        if (target.ChannelId != 0)
        {
            ulong? mentionUserId = isCritical && target.MentionMaintainerOnCritical && target.PrimaryMaintainerId != 0
                ? target.PrimaryMaintainerId
                : null;

            var allowedMentions = mentionUserId is { } uid
                ? new AllowedMentions { UserIds = [uid] }
                : AllowedMentions.None;

            var component = OpsAlertCardBuilder.Build(effectiveCard, mentionUserId);
            var sentMessage = await _sender.SendChannelComponentAsync(
                target.ChannelId,
                component,
                allowedMentions,
                cancellationToken);
            channelSent = sentMessage is not null;
        }

        var dmSent = false;
        if (canSendDm)
        {
            var dmComponent = OpsAlertCardBuilder.Build(effectiveCard, mentionUserId: null);
            dmSent = await _sender.TrySendDirectMessageAsync(
                target.PrimaryMaintainerId,
                dmComponent,
                AllowedMentions.None,
                cancellationToken);
        }

        return channelSent || dmSent
            ? OpsAlertDeliveryOutcome.Sent
            : OpsAlertDeliveryOutcome.Failed;
    }

    private void PruneRecentSendTimes(DateTimeOffset now)
    {
        while (_recentSendTimes.Count > 0 && now - _recentSendTimes.Peek() >= RateLimitWindow)
        {
            _recentSendTimes.Dequeue();
        }
    }

    private void PruneStates(DateTimeOffset now, string? incomingKey)
    {
        if (_options.DedupeWindow > TimeSpan.Zero && _dedupeStates.Count > 0)
        {
            List<string>? expiredKeys = null;
            foreach (var (key, state) in _dedupeStates)
            {
                if (!state.IsActive && now - state.LastSentAt >= _options.DedupeWindow)
                {
                    expiredKeys ??= [];
                    expiredKeys.Add(key);
                }
            }

            if (expiredKeys is not null)
            {
                foreach (var key in expiredKeys)
                {
                    _dedupeStates.Remove(key);
                }
            }
        }

        var maxKeys = Math.Max(1, _options.MaxTrackedDedupeKeys);
        while (_dedupeStates.Count >= maxKeys && (incomingKey is null || !_dedupeStates.ContainsKey(incomingKey)))
        {
            string? oldestKey = null;
            var oldestTime = DateTimeOffset.MaxValue;
            foreach (var (key, state) in _dedupeStates)
            {
                if (state.LastSentAt < oldestTime)
                {
                    oldestTime = state.LastSentAt;
                    oldestKey = key;
                }
            }

            if (oldestKey is null)
            {
                break;
            }

            _dedupeStates.Remove(oldestKey);
        }
    }

    private void LogAlert(OpsAlertCard card, string? dedupeKey)
    {
        var keyText = dedupeKey ?? "(none)";
        if (card.IsRecovery)
        {
            _logger.Info(
                "[恢复][P{Priority}] {BotId} Key={Key}: {Title}",
                (int)card.Severity,
                card.BotId,
                keyText,
                card.Title);
            return;
        }

        switch (card.Severity)
        {
            case IncidentSeverity.Critical:
                _logger.Critical("[告警][P0] {BotId} Key={Key}: {Title}", card.BotId, keyText, card.Title);
                break;
            case IncidentSeverity.Error:
                _logger.Error("[告警][P1] {BotId} Key={Key}: {Title}", card.BotId, keyText, card.Title);
                break;
            case IncidentSeverity.Warning:
                _logger.Warning("[告警][P2] {BotId} Key={Key}: {Title}", card.BotId, keyText, card.Title);
                break;
            default:
                _logger.Info("[提示][P3] {BotId} Key={Key}: {Title}", card.BotId, keyText, card.Title);
                break;
        }
    }

    private sealed class DedupeState
    {
        public IncidentSeverity LastSentSeverity { get; set; }
        public DateTimeOffset LastSentAt { get; set; }
        public DateTimeOffset FirstTriggeredAt { get; set; }
        public int SuppressedCount { get; set; }
        public bool IsActive { get; set; }
    }
}
