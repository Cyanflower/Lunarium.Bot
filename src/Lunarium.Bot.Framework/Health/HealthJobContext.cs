namespace Lunarium.Bot.Framework.Health;

/// <summary>单次托管任务的运行期参数。</summary>
public sealed class HealthJobOptions
{
    /// <summary>展示板可读名称（缺省回落为 <c>jobId</c>）。</summary>
    public string? DisplayName { get; init; }

    /// <summary>单次执行超时时间；为空时不检测执行卡死。</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>超时与漏调度容忍宽限时间（默认 2 分钟）。</summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>下次预期启动时间（UTC）；为空时（且非调度器自动推断）不检测漏调度。</summary>
    public DateTimeOffset? NextExpectedStartAt { get; init; }

    /// <summary>可选的任务开始摘要消息。</summary>
    public string? StartMessage { get; init; }

    /// <summary>为 <see langword="true"/> 且任务失败时按高优告警处理。</summary>
    public bool ImportantOnFailure { get; init; }
}

/// <summary>任务执行体内回填摘要、重要级别与下次调度时间的上下文。</summary>
public sealed class HealthJobContext
{
    public HealthJobContext(
        string jobId,
        string execId,
        DateTimeOffset startedAt,
        string? summary = null,
        bool isImportant = false,
        DateTimeOffset? nextExpectedStartAt = null,
        bool hasExplicitNextExpectedStart = false)
    {
        JobId = jobId;
        ExecId = execId;
        StartedAt = startedAt;
        Summary = summary;
        IsImportant = isImportant;
        NextExpectedStartAt = nextExpectedStartAt;
        HasExplicitNextExpectedStart = hasExplicitNextExpectedStart;
    }

    public string JobId { get; }

    public string ExecId { get; }

    public DateTimeOffset StartedAt { get; }

    public string? Summary { get; private set; }

    public bool IsImportant { get; private set; }

    public bool IsFailed { get; private set; }

    public string? FailureMessage { get; private set; }

    public DateTimeOffset? NextExpectedStartAt { get; private set; }

    internal bool HasExplicitNextExpectedStart { get; private set; }

    /// <summary>设置展示板可读的任务执行摘要。</summary>
    public void SetSummary(string? formatInfo)
    {
        Summary = formatInfo;
    }

    /// <summary>标记本次执行结果是否重要（失败时升级为高优告警）。</summary>
    public void MarkImportant(bool important = true)
    {
        IsImportant = important;
    }

    /// <summary>在任务体内显式标记本次执行失败（不抛出异常，适用于单服隔离汇总等场景）。</summary>
    public void MarkFailed(string? errorMessage, bool important = false)
    {
        IsFailed = true;
        FailureMessage = string.IsNullOrWhiteSpace(errorMessage) ? "任务执行失败" : errorMessage.Trim();
        if (important)
        {
            IsImportant = true;
        }
    }

    /// <summary>显式覆写下次预期启动时间（传 <see langword="null"/> 表示明确关闭本次的漏调度检测）。</summary>
    public void SetNextExpectedStart(DateTimeOffset? nextExpectedStartAt)
    {
        NextExpectedStartAt = nextExpectedStartAt;
        HasExplicitNextExpectedStart = true;
    }
}
