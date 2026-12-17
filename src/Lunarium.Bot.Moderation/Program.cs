using Lunarium.Common;
using Lunarium.Common.Net;
using Lunarium.Logging;
using Lunarium.Logging.Extensions;
using Lunarium.Bot.Framework;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lunarium.Bot.Moderation;

public static class Program
{
    public static async Task Main(string[] args)
    {
        ILogger? rootLogger = null;

        try
        {
            rootLogger = LogConfigurator.Initialize();
            var mainLogger = rootLogger.ForContext("Program");

            var proxyUrl = ProxyUrl.FromEnvironment();
            var token = EnvVar.GetRequired("MODERATION_BOT_TOKEN");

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
                        .AddHostedService(_ => new ModerationBotService(token, rootLogger, proxyUrl));
                })
                .Build();

            mainLogger.Info("🔖 Commit: {Commit}", BuildInfo.Commit);
            mainLogger.Info("🚀 Moderation 服务启动中...");
            mainLogger.Info("🔗 代理: {ProxyUrl}", proxyUrl?.ToString() ?? "未启用");

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                {
                    mainLogger.Error(ex, "💥 发生未捕获的致命异常");
                }
                else
                {
                    mainLogger.Error("💥 发生未捕获的致命异常: {ExceptionObject}", e.ExceptionObject);
                }
            };

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                mainLogger.Error(e.Exception, "⚠️ 检测到未观察的任务异常");
                e.SetObserved();
            };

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
                Console.Error.WriteLine($"💥 服务启动失败: {ex}");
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
