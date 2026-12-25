using System.Collections.Concurrent;

using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.Archive.Health;

/// <summary>
/// <c>Lunarium.Bot.Archive</c> 的健康上报适配层（便于单元测试替换，且对未注入监控的场景零侵入）。
/// </summary>
internal interface IArchiveHealthReporter
{
    void RegisterJobs(IEnumerable<JobRegistrationSpec> jobs);

    Task RunJobAsync(
        string jobId,
        Func<HealthJobContext, Task> action,
        HealthJobOptions? options = null,
        CancellationToken cancellationToken = default);

    void ReportIncident(
        string category,
        IncidentSeverity severity,
        string title,
        string? detail = null,
        string? dedupeKey = null);

    void ResolveIncidentIfActive(
        string category,
        string dedupeKey,
        string title,
        string? detail = null);
}

/// <summary>空实现（用于未注入监控的单元测试兼容）。</summary>
internal sealed class NullArchiveHealthReporter : IArchiveHealthReporter
{
    public static readonly NullArchiveHealthReporter Instance = new();

    private NullArchiveHealthReporter()
    {
    }

    public void RegisterJobs(IEnumerable<JobRegistrationSpec> jobs)
    {
    }

    public async Task RunJobAsync(
        string jobId,
        Func<HealthJobContext, Task> action,
        HealthJobOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        var context = new HealthJobContext(
            jobId,
            execId: string.Empty,
            startedAt: DateTimeOffset.UtcNow,
            isImportant: options?.ImportantOnFailure ?? false,
            nextExpectedStartAt: options?.NextExpectedStartAt,
            hasExplicitNextExpectedStart: options?.NextExpectedStartAt is not null);

        await action(context);
    }

    public void ReportIncident(
        string category,
        IncidentSeverity severity,
        string title,
        string? detail = null,
        string? dedupeKey = null)
    {
    }

    public void ResolveIncidentIfActive(
        string category,
        string dedupeKey,
        string title,
        string? detail = null)
    {
    }
}

/// <summary>
/// 基于 <see cref="HealthMonitor"/> 的生产实现；维护活跃 <c>DedupeKey</c> 集合，避免健康周期重复发送无意义的恢复上报。
/// </summary>
internal sealed class ArchiveHealthReporter : IArchiveHealthReporter
{
    private readonly HealthMonitor _healthMonitor;
    private readonly ConcurrentDictionary<string, byte> _activeIncidentKeys = new(StringComparer.Ordinal);

    public ArchiveHealthReporter(HealthMonitor healthMonitor)
    {
        ArgumentNullException.ThrowIfNull(healthMonitor);
        _healthMonitor = healthMonitor;
    }

    public void RegisterJobs(IEnumerable<JobRegistrationSpec> jobs)
    {
        _healthMonitor.RegisterJobs(jobs);
    }

    public Task RunJobAsync(
        string jobId,
        Func<HealthJobContext, Task> action,
        HealthJobOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return _healthMonitor.RunJobAsync(jobId, action, options, cancellationToken);
    }

    public void ReportIncident(
        string category,
        IncidentSeverity severity,
        string title,
        string? detail = null,
        string? dedupeKey = null)
    {
        if (!string.IsNullOrWhiteSpace(category) && !string.IsNullOrWhiteSpace(dedupeKey))
        {
            _activeIncidentKeys[BuildCompositeKey(category, dedupeKey)] = 1;
        }

        _healthMonitor.ReportIncident(category, severity, title, detail, dedupeKey);
    }

    public void ResolveIncidentIfActive(
        string category,
        string dedupeKey,
        string title,
        string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(dedupeKey))
        {
            return;
        }

        if (!_activeIncidentKeys.TryRemove(BuildCompositeKey(category, dedupeKey), out _))
        {
            return;
        }

        _healthMonitor.ResolveIncident(category, dedupeKey, title, detail);
    }

    private static string BuildCompositeKey(string category, string dedupeKey)
        => $"{category.Trim()}:{dedupeKey.Trim()}";
}
