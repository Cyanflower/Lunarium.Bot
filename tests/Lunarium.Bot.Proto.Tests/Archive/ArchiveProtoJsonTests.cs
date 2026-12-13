using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Lunarium.Bot.Proto.Archive;

namespace Lunarium.Bot.Proto.Tests.Archive;

public sealed class ArchiveProtoJsonTests
{
    [Fact]
    public void PriorityArchiveAddRequest_RoundTripsAllFields()
    {
        var request = new PriorityArchiveAddRequest
        {
            GuildId = 100000000000000001,
            ThreadId = 100000000000000002,
            OperatorId = 100000000000000003,
            Reason = "帖子长期无人回复",
            ExpireAt = new DateTimeOffset(2026, 12, 13, 12, 34, 56, TimeSpan.FromHours(8)),
            ArchiveImmediately = true,
            OnlyExtendExpiration = true,
            SequenceId = "seq-001",
        };

        var json = JsonSerializer.Serialize(request, ArchiveProtoJson.Context.PriorityArchiveAddRequest);
        var result = JsonSerializer.Deserialize(json, ArchiveProtoJson.Context.PriorityArchiveAddRequest);

        Assert.Equal(request, result);
        Assert.Contains("帖子长期无人回复", json);
        Assert.DoesNotContain("\\u", json);
    }

    [Fact]
    public void PriorityArchiveAddRequest_NullExpireAt_IsOmitted()
    {
        var request = new PriorityArchiveAddRequest
        {
            GuildId = 1,
            ThreadId = 2,
            OperatorId = 3,
            Reason = "原因",
            SequenceId = "seq-001",
        };

        var json = JsonSerializer.Serialize(request, ArchiveProtoJson.Context.PriorityArchiveAddRequest);

        Assert.DoesNotContain("ExpireAt", json);
    }

    [Fact]
    public void PriorityArchiveAddResponse_RoundTrips()
    {
        var response = new PriorityArchiveAddResponse
        {
            IsUpdated = true,
            EffectiveExpireAt = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero),
            Message = null,
        };

        var json = JsonSerializer.Serialize(response, ArchiveProtoJson.Context.PriorityArchiveAddResponse);
        var result = JsonSerializer.Deserialize(json, ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        Assert.Equal(response, result);
        Assert.DoesNotContain("Message", json);
    }

    [Fact]
    public void PriorityArchiveRemoveRequest_RoundTrips()
    {
        var request = new PriorityArchiveRemoveRequest
        {
            GuildId = 1,
            ThreadId = 2,
            OperatorId = 3,
            SequenceId = "seq-002",
        };

        Assert.Equal(request, RoundTrip(request, ArchiveProtoJson.Context.PriorityArchiveRemoveRequest));
    }

    [Fact]
    public void SimpleArchiveResponse_RoundTripsMessage()
    {
        var response = new SimpleArchiveResponse { Message = "操作失败：参数非法" };

        var json = JsonSerializer.Serialize(response, ArchiveProtoJson.Context.SimpleArchiveResponse);
        var result = JsonSerializer.Deserialize(json, ArchiveProtoJson.Context.SimpleArchiveResponse);

        Assert.Equal(response, result);
        Assert.Contains("操作失败", json);
        Assert.DoesNotContain("\\u", json);
    }

    [Fact]
    public void ThreadLockRequest_RoundTrips()
    {
        var request = new ThreadLockRequest
        {
            GuildId = 1,
            ThreadId = 2,
            OperatorId = 3,
            Reason = "锁帖原因",
            ExpireAt = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero),
            OnlyExtendExpiration = true,
            SequenceId = "seq-003",
        };

        Assert.Equal(request, RoundTrip(request, ArchiveProtoJson.Context.ThreadLockRequest));
    }

    [Fact]
    public void ThreadLockRequest_PermanentLock_OmitsExpireAt()
    {
        var request = new ThreadLockRequest
        {
            GuildId = 1,
            ThreadId = 2,
            OperatorId = 3,
            Reason = "永久锁帖",
            ExpireAt = null,
            SequenceId = "seq-004",
        };

        var json = JsonSerializer.Serialize(request, ArchiveProtoJson.Context.ThreadLockRequest);

        Assert.DoesNotContain("ExpireAt", json);
    }

    [Fact]
    public void ThreadLockResponse_RoundTrips()
    {
        var response = new ThreadLockResponse
        {
            IsUpdated = false,
            EffectiveExpireAt = null,
            Message = "已永久锁定",
        };

        var json = JsonSerializer.Serialize(response, ArchiveProtoJson.Context.ThreadLockResponse);
        var result = JsonSerializer.Deserialize(json, ArchiveProtoJson.Context.ThreadLockResponse);

        Assert.Equal(response, result);
        Assert.DoesNotContain("EffectiveExpireAt", json);
    }

    [Fact]
    public void ThreadUnlockRequest_RoundTrips()
    {
        var request = new ThreadUnlockRequest
        {
            GuildId = 1,
            ThreadId = 2,
            OperatorId = 3,
            KeepArchived = true,
            SequenceId = "seq-005",
        };

        Assert.Equal(request, RoundTrip(request, ArchiveProtoJson.Context.ThreadUnlockRequest));
    }

    [Fact]
    public void ThreadUnlockResponse_RoundTrips()
    {
        var response = new ThreadUnlockResponse
        {
            WasLocked = true,
            Message = null,
        };

        var json = JsonSerializer.Serialize(response, ArchiveProtoJson.Context.ThreadUnlockResponse);
        var result = JsonSerializer.Deserialize(json, ArchiveProtoJson.Context.ThreadUnlockResponse);

        Assert.Equal(response, result);
        Assert.DoesNotContain("Message", json);
    }

    [Fact]
    public void Deserialization_IsCaseInsensitive()
    {
        const string json = """
            {
              "guildId": 1,
              "threadId": 2,
              "operatorId": 3,
              "reason": "原因",
              "sequenceId": "seq-006"
            }
            """;

        var result = JsonSerializer.Deserialize(json, ArchiveProtoJson.Context.PriorityArchiveAddRequest);

        Assert.Equal(1UL, result.GuildId);
        Assert.Equal(2UL, result.ThreadId);
        Assert.Equal(3UL, result.OperatorId);
        Assert.Equal("原因", result.Reason);
        Assert.Equal("seq-006", result.SequenceId);
    }

    [Fact]
    public void Deserialization_IgnoresUnknownMembers()
    {
        const string json = """
            {
              "GuildId": 1,
              "ThreadId": 2,
              "OperatorId": 3,
              "Reason": "原因",
              "SequenceId": "seq-007",
              "Unknown": 42
            }
            """;

        var result = JsonSerializer.Deserialize(json, ArchiveProtoJson.Context.PriorityArchiveAddRequest);

        Assert.Equal("seq-007", result.SequenceId);
    }

    [Fact]
    public void Deserialization_MissingRequiredMember_Throws()
    {
        const string json = """
            {
              "GuildId": 1,
              "ThreadId": 2,
              "OperatorId": 3,
              "Reason": "原因"
            }
            """;

        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize(json, ArchiveProtoJson.Context.PriorityArchiveAddRequest));
    }

    [Fact]
    public void Options_UseExpectedDefaults()
    {
        Assert.True(ArchiveProtoJson.Options.PropertyNameCaseInsensitive);
        Assert.False(ArchiveProtoJson.Options.WriteIndented);
        Assert.Equal(
            JsonIgnoreCondition.WhenWritingNull,
            ArchiveProtoJson.Options.DefaultIgnoreCondition);
    }

    private static T RoundTrip<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        return JsonSerializer.Deserialize(json, typeInfo)!;
    }
}
