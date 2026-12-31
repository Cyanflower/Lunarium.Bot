using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.Tests.TestSupport;

internal static class TestLoggers
{
    public static ILogger Create(string name = "Test")
    {
        return new LoggerBuilder()
            .SetLoggerName($"{name}-{Guid.NewGuid():N}")
            .Build();
    }
}
