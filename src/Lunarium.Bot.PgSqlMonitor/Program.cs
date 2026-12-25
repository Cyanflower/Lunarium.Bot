using Lunarium.Bot.Framework;
using Lunarium.Logging;
using Lunarium.Logging.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lunarium.Bot.PgSqlMonitor;

/// <summary>
/// 进程入口（无 Discord 轻探针守护进程）。职责只有四段：
/// 配置日志 → 环境准备 → 构建 Host（注册 PgSqlMonitorService）→ 全局异常兜底并运行。
/// </summary>
public class Program
{
    public static async Task Main(string[] args)
    {
        ILogger? rootLogger = null;
        try
        {
            // === 1. 配置日志 ===
            rootLogger = LogConfigurator.Initialize();
            ILogger mainLogger = rootLogger.ForContext("Program");

            // === 2. 环境准备（无 Discord、无代理依赖） ===

            // === 3. 构建 Host ===
            var host = Host.CreateDefaultBuilder(args)
                .ConfigureLogging((_, logging) =>
                {
                    logging.AddLunariumLogger(rootLogger);
                })
                .ConfigureServices(services =>
                {
                    services
                        .Configure<HostOptions>(opts =>
                        {
                            opts.ShutdownTimeout = TimeSpan.FromSeconds(120);
                        })
                        .AddHostedService<PgSqlMonitorService>(_ =>
                            new PgSqlMonitorService(rootLogger));
                })
                .Build();

            mainLogger.Info("🔖 Commit: {Commit}", BuildInfo.Commit);
            mainLogger.Info("🚀 PgSqlMonitor 轻探针启动中...");

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                {
                    mainLogger.Error(ex, "💥 发生未捕获的致命异常");
                }
                else
                {
                    mainLogger.Error("💥 发生未捕获的非 Exception 致命异常: {ExceptionObject}", e.ExceptionObject);
                }
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                mainLogger.Error(e.Exception, "⚠️ 检测到未观察的任务异常");
                e.SetObserved();
            };

            // === 4. 运行 ===
            await host.RunAsync();
            Environment.ExitCode = 0;
        }
        catch (Exception ex)
        {
            if (rootLogger is not null)
            {
                rootLogger.ForContext("Program").Critical(ex, "💥 服务启动失败");
            }
            else
            {
                Console.Write($"💥 服务启动失败: {ex}");
            }

            Environment.ExitCode = 1;
        }
        finally
        {
            if (rootLogger is IAsyncDisposable disposableLogger)
            {
                Console.WriteLine("⏳ 正在关闭日志系统...");
                await disposableLogger.DisposeAsync();
                Console.WriteLine("✅ 日志系统已关闭。");
            }
        }
    }
}
