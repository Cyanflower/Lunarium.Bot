namespace Lunarium.Bot.Framework.Health;


public sealed class BotRegister
{
    public string BinName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string StartupId { get; init; } = string.Empty;
    public int PID { get; init; }
    public long StartTimesnap { get; init; }
}

public sealed class RegisterResponse
{
    public bool Success { get; init; }
    public string AllocRunId { get; init; } = string.Empty;
}

public sealed class HeartbeatSignal
{
    public string RunId { get; init; } = string.Empty;
    public int LatencyMs { get; init; }
}

public sealed class HeartbeatResponse
{
    public bool Success { get; init; }
    public string AllocRunId { get; init; } = string.Empty;
}

public sealed class JobStartReport
{
    public string RunId { get; init; } = string.Empty;
    public string JobId { get; init; } = string.Empty;
    public string ExecId { get; init; } = string.Empty;
    public long StartedAt { get; init; }
    public long Deadline { get; init; }
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromMinutes(2);
    public string? StartMessage { get; init; }
}

public sealed class JobFinishReport
{
    public string RunId { get; init; } = string.Empty;
    public string JobId { get; init; } = string.Empty;
    public string ExecId { get; init; } = string.Empty;

    public bool Success { get; init; }
    public bool Important { get; init; }
    public string? FormatInfo { get; init; } = null;
    public string? ErrorMessage { get; init; } = null;
    public long NextExpectedStartAt { get; init; }
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromMinutes(2);
}
