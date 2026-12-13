using Lunarium.Logging;

namespace Lunarium.Bot.Framework.Tests.TestSupport;

internal static class TestLoggers
{
    public static ILogger Create(string name = "Test")
    {
        // 无 sink 的 logger 不会产生输出；名称加随机后缀，避免 LoggerManager 内的重名。
        return new LoggerBuilder()
            .SetLoggerName($"{name}-{Guid.NewGuid():N}")
            .Build();
    }
}
