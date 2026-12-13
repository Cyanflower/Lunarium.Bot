using System.Text.Json.Serialization;

namespace Lunarium.Bot.Framework.Tests.TestSupport;

internal sealed class EchoRequest
{
    public string Message { get; set; } = string.Empty;
}

internal sealed class EchoResponse
{
    public string Message { get; set; } = string.Empty;
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(EchoRequest))]
[JsonSerializable(typeof(EchoResponse))]
internal partial class TestJsonContext : JsonSerializerContext
{
}
