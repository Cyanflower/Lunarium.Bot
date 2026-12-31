using Lunarium.Common;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping;

/// <summary>
/// 日志初始化。日志级别从环境变量读取（由 systemd 的 <c>Environment=FILE_LOG_LEVEL=...</c> 提供）。
/// </summary>
public static class LogConfigurator
{
    /// <summary>
    /// 日志上下文的根前缀，与 <see cref="StarHoppingBotService"/> 里 <c>ForContext</c> 的值一致。
    /// </summary>
    public const string RootContext = "StarHoppingBot";

    /// <summary>
    /// 仅审计：这些上下文只写 <c>Logs/Audit/Audit.log</c>，不重复写 Runtime.log。
    /// </summary>
    private static readonly List<string> AuditOnlyPrefixes = [$"{RootContext}.Audit"];

    /// <summary>
    /// 审计 + 运行时：用户/管理交互日志两边都留。
    /// </summary>
    private static readonly List<string> SharedAuditPrefixes = [$"{RootContext}.AppInteraction"];

    public static ILogger Initialize()
    {
        var fileLogLevel = EnvVar.Get("FILE_LOG_LEVEL")?.AsEnum<LogLevel>(defaultValue: LogLevel.Info) ?? LogLevel.Info;
        var consoleLogLevel = EnvVar.Get("CONSOLE_LOG_LEVEL")?.AsEnum<LogLevel>(defaultValue: LogLevel.Info) ?? LogLevel.Info;

        GlobalConfigurator.Configure()
            .UseCustomTimezone(TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"))
            .UseJsonISO8601Timestamp()
            .UseTextCustomTimestamp("yyyy-MM-dd HH:mm:ss.fff zzz")
            .EnableAutoDestructuring()
            .Apply();

        return new LoggerBuilder()
            .SetLoggerName("Runtime")
            .AddSizedRotatingFileSink(
                logFilePath: "Logs/Runtime/Runtime.log",
                maxFileSizeMB: 10,
                maxFile: 5,
                FilterConfig: new FilterConfig
                {
                    ContextFilterExcludes = [.. AuditOnlyPrefixes],
                    LogMinLevel = fileLogLevel
                })
            .AddSizedRotatingFileSink(
                logFilePath: "Logs/Audit/Audit.log",
                maxFileSizeMB: 10,
                maxFile: 10,
                FilterConfig: new FilterConfig
                {
                    ContextFilterIncludes = [.. AuditOnlyPrefixes, .. SharedAuditPrefixes],
                    LogMinLevel = fileLogLevel
                })
            .AddSizedRotatingFileSink(
                logFilePath: "Logs/EW/Error.log",
                maxFileSizeMB: 10,
                maxFile: 5,
                FilterConfig: new FilterConfig
                {
                    LogMinLevel = LogLevel.Error
                })
            .AddSizedRotatingFileSink(
                logFilePath: "Logs/EW/Warning.log",
                maxFileSizeMB: 10,
                maxFile: 5,
                FilterConfig: new FilterConfig
                {
                    LogMinLevel = LogLevel.Warning,
                    LogMaxLevel = LogLevel.Warning
                })
            .AddConsoleSink(
                FilterConfig: new FilterConfig
                {
                    LogMinLevel = consoleLogLevel
                })
            .Build();
    }
}
