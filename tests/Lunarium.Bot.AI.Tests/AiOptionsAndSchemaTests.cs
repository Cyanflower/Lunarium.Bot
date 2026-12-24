using System.Text.Json.Nodes;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lunarium.Bot.AI.Tests;

public sealed class AiOptionsAndSchemaTests
{
    [Fact]
    public void AiSchema_ExportsStrictAdditionalPropertiesFalse_AndSanitizesNames()
    {
        var schema = AiSchema.Export(AgentTestJsonContext.Default.VerdictOutput);
        var obj = schema.AsObject();
        Assert.Equal("object", obj["type"]?.GetValue<string>());
        Assert.False(obj["additionalProperties"]!.GetValue<bool>());

        Assert.Equal("VerdictOutput", AiSchema.NameFor(typeof(VerdictOutput)));
        var sanitized = AiSchema.NameFor(typeof(List<string>));
        Assert.DoesNotContain('`', sanitized);
        Assert.True(sanitized.Length <= 64);
    }

    [Fact]
    public void AiOutputFormat_JsonSchema_RejectsInvalidSchemaNames()
    {
        var dummySchema = JsonNode.Parse("""{"type":"object"}""")!;

        Assert.Throws<ArgumentException>(() => AiOutputFormat.JsonSchema("bad name!", dummySchema));
        Assert.Throws<ArgumentException>(() => AiOutputFormat.JsonSchema(new string('a', 65), dummySchema));
        Assert.Throws<ArgumentException>(() => AiOutputFormat.JsonSchema("   ", dummySchema));

        var valid = AiOutputFormat.JsonSchema("Valid_Name-01", dummySchema);
        Assert.Equal(AiOutputFormatKind.JsonSchema, valid.Kind);
        Assert.Equal("Valid_Name-01", valid.SchemaName);

        var jsonObject = AiOutputFormat.JsonObject;
        Assert.Equal(AiOutputFormatKind.JsonObject, jsonObject.Kind);
        Assert.Null(jsonObject.SchemaName);
        Assert.Null(jsonObject.Schema);
    }

    [Fact]
    public async Task AddLunariumAi_ValidatesAiOptionsBounds()
    {
        await AssertValidationFails(o => o.BaseUrl = new Uri("/relative", UriKind.Relative));
        await AssertValidationFails(o => o.RequestTimeout = TimeSpan.Zero);
        await AssertValidationFails(o => o.MaxRetries = -1);
        await AssertValidationFails(o => o.MaxInputCharacters = 0);
    }

    private static async Task AssertValidationFails(Action<AiOptions> mutate)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger>(_ => new LoggerBuilder().SetLoggerName($"OptTest-{Guid.NewGuid():N}").Build());
        services.AddLunariumAi(mutate);

        await using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AiOptions>>().Value);
    }
}
