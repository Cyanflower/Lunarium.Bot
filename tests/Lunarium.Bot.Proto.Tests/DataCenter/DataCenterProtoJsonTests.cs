using System.Text.Json;

using Lunarium.Bot.Proto.DataCenter;

namespace Lunarium.Bot.Proto.Tests.DataCenter;

public sealed class DataCenterProtoJsonTests
{
    [Fact]
    public void Route_MatchesContract()
    {
        Assert.Equal("/api/datacenter/work/updated", DataCenterProtoRoutes.WorkUpdated);
    }

    [Fact]
    public void DeserializeRequest_IntegerIds_AndOptionalFieldsProvided()
    {
        const string json = """
            {
              "threadId": 1337465200609202318,
              "authorId": 867658156510150716,
              "sequenceId": "rel-20261227-0001",
              "messageId": 1586278866832457729,
              "updatedJumpUrl": "https://discord.com/channels/1/2/3",
              "updatedAt": "2026-12-27T00:00:00Z"
            }
            """;

        var req = JsonSerializer.Deserialize(json, DataCenterProtoJson.Context.WorkUpdatedRequest);

        Assert.NotNull(req);
        Assert.Equal(1337465200609202318UL, req.ThreadId);
        Assert.Equal(867658156510150716UL, req.AuthorId);
        Assert.Equal("rel-20261227-0001", req.SequenceId);
        Assert.Equal(1586278866832457729UL, req.MessageId);
        Assert.Equal("https://discord.com/channels/1/2/3", req.UpdatedJumpUrl);
        Assert.Equal(new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero), req.UpdatedAt);
    }

    [Fact]
    public void DeserializeRequest_StringIds_AndCaseInsensitiveKeys()
    {
        const string json = """
            {
              "ThreadId": "1337465200609202318",
              "AUTHORID": "867658156510150716",
              "SequenceId": "seq-str-01",
              "MESSAGEID": "1586278866832457729"
            }
            """;

        var req = JsonSerializer.Deserialize(json, DataCenterProtoJson.Context.WorkUpdatedRequest);

        Assert.NotNull(req);
        Assert.Equal(1337465200609202318UL, req.ThreadId);
        Assert.Equal(867658156510150716UL, req.AuthorId);
        Assert.Equal("seq-str-01", req.SequenceId);
        Assert.Equal(1586278866832457729UL, req.MessageId);
        Assert.Null(req.UpdatedJumpUrl);
        Assert.Null(req.UpdatedAt);
    }

    [Fact]
    public void DeserializeRequest_OptionalFieldsOmittedOrNull()
    {
        const string omittedJson = """
            {
              "threadId": 123,
              "authorId": 456,
              "sequenceId": "seq-omitted"
            }
            """;
        const string nullJson = """
            {
              "threadId": 123,
              "authorId": 456,
              "sequenceId": "seq-null",
              "messageId": null,
              "updatedJumpUrl": null,
              "updatedAt": null
            }
            """;

        var omitted = JsonSerializer.Deserialize(omittedJson, DataCenterProtoJson.Context.WorkUpdatedRequest);
        var withNulls = JsonSerializer.Deserialize(nullJson, DataCenterProtoJson.Context.WorkUpdatedRequest);

        Assert.NotNull(omitted);
        Assert.Null(omitted.MessageId);
        Assert.Null(omitted.UpdatedJumpUrl);
        Assert.Null(omitted.UpdatedAt);

        Assert.NotNull(withNulls);
        Assert.Null(withNulls.MessageId);
        Assert.Null(withNulls.UpdatedJumpUrl);
        Assert.Null(withNulls.UpdatedAt);
    }

    [Fact]
    public void SerializeResponse_Success_UsesCamelCaseAndOmitsMessage()
    {
        var response = new WorkUpdatedResponse
        {
            Updated = true,
            ThreadId = 1337465200609202318UL,
            AuthorId = 867658156510150716UL,
            SequenceId = "rel-20261227-0001",
            UpdateCount = 3,
            UpdatedAt = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero),
            UpdatedJumpUrl = "https://discord.com/channels/1/2/3",
        };

        var json = JsonSerializer.Serialize(response, DataCenterProtoJson.Context.WorkUpdatedResponse);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("updated").GetBoolean());
        Assert.Equal(1337465200609202318UL, root.GetProperty("threadId").GetUInt64());
        Assert.Equal(867658156510150716UL, root.GetProperty("authorId").GetUInt64());
        Assert.Equal("rel-20261227-0001", root.GetProperty("sequenceId").GetString());
        Assert.Equal(3, root.GetProperty("updateCount").GetInt32());
        Assert.Equal("https://discord.com/channels/1/2/3", root.GetProperty("updatedJumpUrl").GetString());
        Assert.False(root.TryGetProperty("message", out _));
    }

    [Fact]
    public void SerializeResponse_Failure_OnlyContainsUnescapedMessage()
    {
        var response = new WorkUpdatedResponse
        {
            Message = "未找到帖子 123456",
        };

        var json = JsonSerializer.Serialize(response, DataCenterProtoJson.Context.WorkUpdatedResponse);

        Assert.Equal("{\"message\":\"未找到帖子 123456\"}", json);
        Assert.DoesNotContain("\\u", json);
    }
}
