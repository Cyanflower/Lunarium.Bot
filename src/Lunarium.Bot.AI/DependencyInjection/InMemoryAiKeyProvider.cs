using System.Text;
using Lunarium.Common;
using Lunarium.Logging;

namespace Lunarium.Bot.AI.DependencyInjection;

/// <summary>
///     默认的 Key 解析链：显式配置 → 运行期设置 → 密钥文件（<see cref="AiOptions.ApiKeyFile"/>）→ 环境变量。
/// </summary>
/// <remarks>
///     运行期值只存在内存里（<c>volatile</c> 引用赋值是原子的），
///     因此读取无需加锁，也不会产生任何磁盘或环境变量副作用；
///     密钥文件按次安全读取（上限 4 KB、自动 Trim 尾随换行），支持免重启替换磁盘密钥文件。
/// </remarks>
internal sealed class InMemoryAiKeyProvider : IAiKeyProvider, IAiKeyConfigurator
{
    private const int MaxKeyFileBytes = 4096;

    private readonly IAiOptionsAccessor _options;
    private readonly ILogger? _logger;

    private volatile string? _runtimeKey;

    public InMemoryAiKeyProvider(IAiOptionsAccessor options, ILogger? logger = null)
    {
        _options = options;
        _logger = logger?.ForContext("Lunarium.AI.KeyProvider");
    }

    public bool HasRuntimeKey => _runtimeKey is not null;

    public void SetApiKey(string? apiKey)
    {
        _runtimeKey = Normalize(apiKey);
    }

    public string? GetApiKey() => ResolveKey().Key;

    public AiKeySource GetActiveKeySource() => ResolveKey().Source;

    private (string? Key, AiKeySource Source) ResolveKey()
    {
        var options = _options.CurrentValue;

        if (Normalize(options.ApiKey) is { } configured)
        {
            return (configured, AiKeySource.ExplicitOption);
        }

        if (_runtimeKey is { } runtime)
        {
            return (runtime, AiKeySource.Runtime);
        }

        if (ReadKeyFromFile(options.ApiKeyFile) is { } fromFile)
        {
            return (fromFile, AiKeySource.SecretFile);
        }

        var variable = options.ApiKeyEnvironmentVariable;
        if (!string.IsNullOrWhiteSpace(variable)
            && EnvVar.Get(variable.Trim())?.Value is { } fromEnv)
        {
            return (fromEnv, AiKeySource.EnvironmentVariable);
        }

        return (null, AiKeySource.None);
    }

    private string? ReadKeyFromFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var resolvedPath = filePath.Trim();
        try
        {
            if (!File.Exists(resolvedPath))
            {
                return null;
            }

            using var stream = new FileStream(
                resolvedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);

            var buffer = new byte[MaxKeyFileBytes + 1];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead > MaxKeyFileBytes)
            {
                _logger?.Warning(
                    "AI 密钥文件体积超过上限（{MaxBytes} 字节），已拒绝读取: Path={Path}",
                    MaxKeyFileBytes, resolvedPath);
                return null;
            }

            return Normalize(Encoding.UTF8.GetString(buffer, 0, totalRead));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _logger?.Warning(ex, "读取 AI 密钥文件失败，已跳过并回落: Path={Path}", resolvedPath);
            return null;
        }
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
