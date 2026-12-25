using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.Proto.Tests.Health;

public sealed class HealthProtoJsonTests
{
    [Fact]
    public void BotRegisterRequest_RoundTripsAllFieldsAndInitialJobs()
    {
        var request = new BotRegisterRequest
        {
            BotId = "Lunarium.Bot.Ticket",
            BinName = "Lunarium.Bot.Ticket",
            Version = "abc1234",
            StartupId = "startup-001",
            Pid = 4242,
            StartedAt = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(8)),
            SystemdUnit = "lunariumbot-ticket.service",
            InitialJobs =
            [
                new JobRegistrationSpec
                {
                    JobId = "archive-cycle",
                    DisplayName = "定期归档",
                    NextExpectedStartAt = new DateTimeOffset(2026, 12, 24, 12, 5, 0, TimeSpan.Zero),
                    GracePeriodSeconds = 90,
                },
            ],
        };

        var json = JsonSerializer.Serialize(request, HealthProtoJson.Context.BotRegisterRequest);
        var result = JsonSerializer.Deserialize(json, HealthProtoJson.Context.BotRegisterRequest);

        Assert.NotNull(result);
        Assert.Equal(request.BotId, result.BotId);
        Assert.Equal(request.BinName, result.BinName);
        Assert.Equal(request.Version, result.Version);
        Assert.Equal(request.StartupId, result.StartupId);
        Assert.Equal(request.Pid, result.Pid);
        Assert.Equal(request.StartedAt, result.StartedAt);
        Assert.Equal(request.SystemdUnit, result.SystemdUnit);
        Assert.Equal(request.InitialJobs, result.InitialJobs);
        Assert.Contains("定期归档", json);
        Assert.DoesNotContain("\\u", json);
    }

    [Fact]
    public void BotRegisterResponse_RoundTrips()
    {
        var response = new BotRegisterResponse
        {
            Success = true,
            AllocRunId = "run-001",
            HeartbeatIntervalSeconds = 15,
            HeartbeatTimeoutSeconds = 45,
            DuplicateConflict = true,
            Warning = "检测到旧 PID 仍存活",
        };

        var json = JsonSerializer.Serialize(response, HealthProtoJson.Context.BotRegisterResponse);
        var result = JsonSerializer.Deserialize(json, HealthProtoJson.Context.BotRegisterResponse);

        Assert.Equal(response, result);
        Assert.Contains("检测到旧 PID 仍存活", json);
        Assert.DoesNotContain("\\u", json);
    }

    [Fact]
    public void HeartbeatRequest_RoundTrips()
    {
        var request = new HeartbeatRequest
        {
            RunId = "run-001",
            ConnectionState = "Connected",
            LatencyMs = 42,
            WorkingSetBytes = 128L * 1024 * 1024,
            GcHeapBytes = 32L * 1024 * 1024,
            ThreadCount = 16,
            SentAt = new DateTimeOffset(2026, 12, 24, 12, 0, 15, TimeSpan.Zero),
        };

        Assert.Equal(request, RoundTrip(request, HealthProtoJson.Context.HeartbeatRequest));
    }

    [Fact]
    public void JobStartRequest_RoundTripsAndOmitsNulls()
    {
        var request = new JobStartRequest
        {
            RunId = "run-001",
            JobId = "sync-job",
            ExecId = "exec-001",
            StartedAt = new DateTimeOffset(2026, 12, 24, 12, 1, 0, TimeSpan.Zero),
            GracePeriodSeconds = 120,
        };

        var json = JsonSerializer.Serialize(request, HealthProtoJson.Context.JobStartRequest);
        var result = JsonSerializer.Deserialize(json, HealthProtoJson.Context.JobStartRequest);

        Assert.Equal(request, result);
        Assert.DoesNotContain("DisplayName", json);
        Assert.DoesNotContain("DeadlineAt", json);
        Assert.DoesNotContain("StartMessage", json);
    }

    [Fact]
    public void JobFinishRequest_RoundTrips()
    {
        var request = new JobFinishRequest
        {
            RunId = "run-001",
            JobId = "sync-job",
            ExecId = "exec-001",
            FinishedAt = new DateTimeOffset(2026, 12, 24, 12, 1, 5, TimeSpan.Zero),
            DurationMs = 5000,
            Success = false,
            Important = true,
            FormatInfo = "已处理 3 条记录",
            ErrorMessage = "上游接口超时",
            NextExpectedStartAt = new DateTimeOffset(2026, 12, 24, 12, 6, 0, TimeSpan.Zero),
            GracePeriodSeconds = 180,
        };

        var json = JsonSerializer.Serialize(request, HealthProtoJson.Context.JobFinishRequest);
        var result = JsonSerializer.Deserialize(json, HealthProtoJson.Context.JobFinishRequest);

        Assert.Equal(request, result);
        Assert.Contains("已处理 3 条记录", json);
        Assert.DoesNotContain("\\u", json);
    }

    [Fact]
    public void IncidentSeverity_MapsDirectlyToPriorityLevels()
    {
        Assert.Equal(0, (int)IncidentSeverity.Critical);
        Assert.Equal(1, (int)IncidentSeverity.Error);
        Assert.Equal(2, (int)IncidentSeverity.Warning);
        Assert.Equal(3, (int)IncidentSeverity.Info);
        Assert.Equal("P0", $"P{(int)IncidentSeverity.Critical}");
        Assert.Equal("P3", $"P{(int)IncidentSeverity.Info}");
    }

    [Fact]
    public void IncidentReportRequest_SerializesSeverityAsStringAndRoundTrips()
    {
        var request = new IncidentReportRequest
        {
            RunId = "run-001",
            Category = "AI",
            Severity = IncidentSeverity.Critical,
            Title = "模型 API 鉴权失败",
            Detail = "HTTP 401",
            DedupeKey = "ai-auth",
            Resolved = false,
            OccurredAt = new DateTimeOffset(2026, 12, 24, 12, 2, 0, TimeSpan.Zero),
        };

        var json = JsonSerializer.Serialize(request, HealthProtoJson.Context.IncidentReportRequest);
        var result = JsonSerializer.Deserialize(json, HealthProtoJson.Context.IncidentReportRequest);

        Assert.Equal(request, result);
        Assert.Contains("\"Severity\":\"Critical\"", json);
        Assert.DoesNotContain("\\u", json);
    }

    [Fact]
    public void BotShutdownRequest_AndHealthAckResponse_RoundTrip()
    {
        var shutdown = new BotShutdownRequest
        {
            RunId = "run-001",
            Reason = "发布重启",
            SentAt = new DateTimeOffset(2026, 12, 24, 12, 3, 0, TimeSpan.Zero),
        };
        var ack = new HealthAckResponse
        {
            Accepted = false,
            NeedReRegister = true,
            Message = null,
        };

        Assert.Equal(shutdown, RoundTrip(shutdown, HealthProtoJson.Context.BotShutdownRequest));
        var ackJson = JsonSerializer.Serialize(ack, HealthProtoJson.Context.HealthAckResponse);
        Assert.Equal(ack, JsonSerializer.Deserialize(ackJson, HealthProtoJson.Context.HealthAckResponse));
        Assert.DoesNotContain("Message", ackJson);
    }

    [Fact]
    public void PanelReportRequest_RoundTripsAllFieldsAndStatusAsString()
    {
        var request = new PanelReportRequest
        {
            RunId = "run-pg-1",
            PanelId = "pgsql-primary",
            Title = "🐘 PostgreSQL 性能与健康监控面板",
            StatusLevel = PanelStatusLevel.Degraded,
            Description = "连接数偏高",
            Fields =
            [
                new PanelFieldSpec { Name = "TPS", Value = "120/s", Inline = true },
                new PanelFieldSpec { Name = "Top SQL", Value = "SELECT 1", Inline = false },
            ],
            UpdatedAt = new DateTimeOffset(2026, 12, 25, 14, 0, 0, TimeSpan.Zero),
        };

        var json = JsonSerializer.Serialize(request, HealthProtoJson.Context.PanelReportRequest);
        var result = JsonSerializer.Deserialize(json, HealthProtoJson.Context.PanelReportRequest);

        Assert.NotNull(result);
        Assert.Equal(request.RunId, result.RunId);
        Assert.Equal(request.PanelId, result.PanelId);
        Assert.Equal(request.Title, result.Title);
        Assert.Equal(request.StatusLevel, result.StatusLevel);
        Assert.Equal(request.Description, result.Description);
        Assert.Equal(request.UpdatedAt, result.UpdatedAt);
        Assert.Equal(request.Fields, result.Fields);
        Assert.Contains("\"StatusLevel\":\"Degraded\"", json);
        Assert.Contains("PostgreSQL 性能与健康监控面板", json);
        Assert.Contains("连接数偏高", json);
    }

    [Fact]
    public void Deserialization_IsCaseInsensitive_AndIgnoresUnknownMembers()
    {
        const string json = """
            {
              "runId": "run-xyz",
              "connectionState": "Connected",
              "latencyMs": 33,
              "unknownField": true
            }
            """;

        var result = JsonSerializer.Deserialize(json, HealthProtoJson.Context.HeartbeatRequest);

        Assert.NotNull(result);
        Assert.Equal("run-xyz", result.RunId);
        Assert.Equal("Connected", result.ConnectionState);
        Assert.Equal(33, result.LatencyMs);
    }

    [Fact]
    public void Deserialization_MissingRequiredMember_Throws()
    {
        const string json = """
            {
              "RunId": "run-xyz"
            }
            """;

        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize(json, HealthProtoJson.Context.HeartbeatRequest));
    }

    [Fact]
    public void Options_UseExpectedDefaults()
    {
        Assert.True(HealthProtoJson.Options.PropertyNameCaseInsensitive);
        Assert.False(HealthProtoJson.Options.WriteIndented);
        Assert.Equal(
            JsonIgnoreCondition.WhenWritingNull,
            HealthProtoJson.Options.DefaultIgnoreCondition);
    }

    private static T RoundTrip<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        return JsonSerializer.Deserialize(json, typeInfo)!;
    }
}
