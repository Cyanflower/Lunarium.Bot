using System.Collections.Concurrent;

using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Proto.Health;
using Lunarium.Bot.Ticket.Health;

namespace Lunarium.Bot.Ticket.Tests.TestSupport;

internal sealed record RecordedJobRun(
    string JobId,
    string? DisplayName,
    string? Summary,
    bool IsFailed,
    string? FailureMessage,
    bool IsImportant,
    DateTimeOffset? NextExpectedStartAt);

internal sealed record RecordedIncident(
    string Category,
    IncidentSeverity Severity,
    string Title,
    string? Detail,
    string? DedupeKey);

internal sealed record RecordedResolve(
    string Category,
    string DedupeKey,
    string Title,
    string? Detail);

internal sealed class RecordingTicketHealthReporter : ITicketHealthReporter
{
    private readonly ConcurrentDictionary<string, byte> _activeKeys = new(StringComparer.Ordinal);

    public ConcurrentQueue<JobRegistrationSpec> RegisteredJobs { get; } = new();
    public ConcurrentQueue<RecordedJobRun> JobRuns { get; } = new();
    public ConcurrentQueue<RecordedIncident> Incidents { get; } = new();
    public ConcurrentQueue<RecordedResolve> Resolves { get; } = new();

    public void RegisterJobs(IEnumerable<JobRegistrationSpec> jobs)
    {
        foreach (var job in jobs)
        {
            RegisteredJobs.Enqueue(job);
        }
    }

    public async Task RunJobAsync(
        string jobId,
        Func<HealthJobContext, Task> action,
        HealthJobOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var context = new HealthJobContext(
            jobId,
            execId: $"exec-{Guid.NewGuid():N}",
            startedAt: DateTimeOffset.UtcNow,
            isImportant: options?.ImportantOnFailure ?? false,
            nextExpectedStartAt: options?.NextExpectedStartAt,
            hasExplicitNextExpectedStart: options?.NextExpectedStartAt is not null);

        var failed = false;
        string? failureMessage = null;
        try
        {
            await action(context);
            failed = context.IsFailed;
            failureMessage = context.FailureMessage;
        }
        catch (Exception ex)
        {
            failed = true;
            failureMessage = $"{ex.GetType().Name}: {ex.Message}";
            throw;
        }
        finally
        {
            JobRuns.Enqueue(new RecordedJobRun(
                jobId,
                options?.DisplayName,
                context.Summary,
                failed,
                failureMessage,
                context.IsImportant && failed,
                context.NextExpectedStartAt));
        }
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
            _activeKeys[$"{category.Trim()}:{dedupeKey.Trim()}"] = 1;
        }

        Incidents.Enqueue(new RecordedIncident(category, severity, title, detail, dedupeKey));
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

        if (!_activeKeys.TryRemove($"{category.Trim()}:{dedupeKey.Trim()}", out _))
        {
            return;
        }

        Resolves.Enqueue(new RecordedResolve(category, dedupeKey, title, detail));
    }
}
