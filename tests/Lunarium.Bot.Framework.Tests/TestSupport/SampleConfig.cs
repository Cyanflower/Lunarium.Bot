using System.ComponentModel.DataAnnotations;

using Lunarium.Bot.Framework.Configuration;

namespace Lunarium.Bot.Framework.Tests.TestSupport;

internal sealed class SampleConfig : IValidatableObject
{
    public string Name { get; set; } = string.Empty;

    [SnowflakeId]
    public ulong ChannelId { get; set; }

    public SampleNestedConfig Nested { get; set; } = new();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return new ValidationResult("Name 不能为空", [nameof(Name)]);
        }

        foreach (var result in ConfigValidation.Check(Nested, nameof(Nested)))
        {
            yield return result;
        }
    }
}

internal sealed class SampleNestedConfig
{
    [Range(1, 100)]
    public int Limit { get; set; } = 1;
}
