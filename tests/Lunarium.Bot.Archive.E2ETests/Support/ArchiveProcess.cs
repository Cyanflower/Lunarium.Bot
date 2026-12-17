using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lunarium.Bot.Archive.E2ETests.Support;

internal sealed class ArchiveProcess : IAsyncDisposable
{
    private const string ConfigFileName = "appsettings.json";
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(90);

    private readonly E2EEnvironment _environment;
    private readonly RunDirectory _runDirectory;
    private readonly ulong _guildId;
    private readonly ulong _ownerId;
    private readonly ulong _staffChannelId;
    private readonly ulong _auditLogChannelId;
    private readonly object _logLock = new();
    private readonly StringBuilder _stdout = new();
    private readonly StringBuilder _stderr = new();

    private Process? _process;

    public ArchiveProcess(
        E2EEnvironment environment,
        RunDirectory runDirectory,
        ulong staffChannelId,
        ulong auditLogChannelId,
        ulong ownerId)
    {
        _environment = environment;
        _runDirectory = runDirectory;
        _staffChannelId = staffChannelId;
        _auditLogChannelId = auditLogChannelId;
        _ownerId = ownerId;
        _guildId = environment.GuildId;

        RpcPort = TestPorts.GetFreeLoopbackPort();
        RpcToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        WriteConfig();
    }

    public int RpcPort { get; }
    public string RpcToken { get; }

    public async Task StartAsync()
    {
        if (_process is not null)
        {
            throw new InvalidOperationException("Archive 进程已在运行。");
        }

        var process = new Process
        {
            StartInfo = BuildStartInfo(),
            EnableRaisingEvents = true,
        };

        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                lock (_logLock)
                {
                    _stdout.AppendLine(args.Data);
                }
            }
        };

        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                lock (_logLock)
                {
                    _stderr.AppendLine(args.Data);
                }
            }
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("无法启动 Archive 进程。");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;

        try
        {
            await WaitForHealthyAsync(process);
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    public async Task RestartAsync()
    {
        await StopAsync();
        await StartAsync();
    }

    public async Task StopAsync()
    {
        var process = _process;
        if (process is null)
        {
            return;
        }

        _process = null;

        try
        {
            if (!process.HasExited)
            {
                SendTermSignal(process.Id);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }
        finally
        {
            process.Dispose();
            WriteLogs();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private ProcessStartInfo BuildStartInfo()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = _runDirectory.ConfigDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add(Path.Combine(_runDirectory.BinDir, "Lunarium.Bot.Archive.dll"));
        startInfo.Environment["ARCHIVE_BOT_TOKEN"] = _environment.ArchiveBotToken;
        startInfo.Environment["ARCHIVE_RPC_TOKEN"] = RpcToken;
        startInfo.Environment["CONSOLE_LOG_LEVEL"] = "Warning";
        startInfo.Environment["FILE_LOG_LEVEL"] = "Debug";
        return startInfo;
    }

    private void WriteConfig()
    {
        var config = new
        {
            DeployerConfig = new
            {
                DeployerIds = new[] { _ownerId },
                PrimaryMaintainerId = _ownerId,
                LogChannelId = _staffChannelId,
                AllowModifyByInteraction = false,
            },
            HealthConfig = new
            {
                Enabled = false,
                Host = "127.0.0.1",
                Port = 52000,
            },
            RpcConfig = new
            {
                Local = new
                {
                    Enabled = true,
                    Host = "127.0.0.1",
                    Port = RpcPort,
                    AuthTokenEnvVar = "ARCHIVE_RPC_TOKEN",
                },
                Remote = new Dictionary<string, object>(),
            },
            GuildConfigs = new Dictionary<ulong, object>
            {
                [_guildId] = new
                {
                    ArchiveLimit = 970,
                    PinnedMonitoringChannelIds = Array.Empty<ulong>(),
                    StaffChannelId = _staffChannelId,
                    AuditLogChannelId = _auditLogChannelId,
                    StaffRoleIds = Array.Empty<ulong>(),
                },
            },
            IntervalMin = 5,
        };

        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(_runDirectory.ConfigDir, ConfigFileName), json);
    }

    private async Task WaitForHealthyAsync(Process process)
    {
        using var handler = new System.Net.Http.SocketsHttpHandler { UseProxy = false };
        using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(1) };
        var deadline = DateTime.UtcNow + ReadyTimeout;

        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"Archive 进程启动后提前退出（ExitCode={process.ExitCode}）。{GetLogTail()}");
            }

            try
            {
                using var response = await httpClient.GetAsync($"http://127.0.0.1:{RpcPort}/healthz");
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"等待 Archive /healthz 超时（{ReadyTimeout.TotalSeconds}s）。{GetLogTail()}");
    }

    private static void SendTermSignal(int processId)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "kill",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("-TERM");
            startInfo.ArgumentList.Add(processId.ToString());

            using var killProcess = Process.Start(startInfo);
            killProcess?.WaitForExit(5000);
        }
        catch (Exception)
        {
            // 停止失败的兜底由调用方的 Kill 处理。
        }
    }

    private void WriteLogs()
    {
        try
        {
            lock (_logLock)
            {
                File.WriteAllText(Path.Combine(_runDirectory.LogsDir, "stdout.log"), _stdout.ToString());
                File.WriteAllText(Path.Combine(_runDirectory.LogsDir, "stderr.log"), _stderr.ToString());
            }
        }
        catch (IOException)
        {
        }
    }

    private string GetLogTail()
    {
        lock (_logLock)
        {
            const int maxLength = 4000;
            var stdout = _stdout.ToString();
            var stderr = _stderr.ToString();
            var tail = new StringBuilder();
            tail.AppendLine("--- stdout ---");
            tail.AppendLine(stdout.Length <= maxLength ? stdout : stdout[^maxLength..]);
            tail.AppendLine("--- stderr ---");
            tail.AppendLine(stderr.Length <= maxLength ? stderr : stderr[^maxLength..]);

            try
            {
                var runtimeLog = Path.Combine(_runDirectory.ConfigDir, "Logs", "Runtime", "Runtime.log");
                if (File.Exists(runtimeLog))
                {
                    var text = File.ReadAllText(runtimeLog);
                    tail.AppendLine("--- runtime.log ---");
                    tail.AppendLine(text.Length <= maxLength ? text : text[^maxLength..]);
                }
            }
            catch (IOException)
            {
            }

            return tail.ToString();
        }
    }
}
