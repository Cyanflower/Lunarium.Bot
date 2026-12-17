using System.Text;
using Lunarium.Common;
using Lunarium.Logging;

namespace Lunarium.Bot.Framework.Configuration;

/// <summary>
/// 密钥安全读取工具：支持优先从独立密钥文件读取，缺失或为空时回落到环境变量。
/// <para>
/// 读取文件时限制最大字节数（4 KB）并自动 <see cref="string.Trim()"/> 去除尾随换行，
/// 任何路径下均绝不在日志中输出密钥原文。
/// </para>
/// </summary>
public static class SecretFileReader
{
    /// <summary>密钥文件允许的最大读取字节数（4 KB），防止配置误指大文件导致内存暴涨。</summary>
    public const int MaxSecretBytes = 4096;

    /// <summary>
    /// 按「密钥文件 → 环境变量」顺序读取密钥；都未配置或文件不可读时返回 <see langword="null"/>。
    /// </summary>
    public static string? ReadSecret(
        string? filePath,
        string? envVarName,
        ILogger? logger = null,
        string? label = null)
    {
        var fromFile = ReadFile(filePath, logger, label);
        if (fromFile is not null)
        {
            return fromFile;
        }

        if (!string.IsNullOrWhiteSpace(envVarName))
        {
            return EnvVar.Get(envVarName.Trim())?.Value;
        }

        return null;
    }

    /// <summary>
    /// 仅从指定路径安全读取密钥文件；路径为空、文件不存在、无权限、超过 4 KB 或内容为空白时均返回 <see langword="null"/>。
    /// </summary>
    public static string? ReadFile(
        string? filePath,
        ILogger? logger = null,
        string? label = null) =>
        TryReadFile(filePath, out var secret, out _, logger, label) ? secret : null;

    /// <summary>
    /// 从指定路径安全读取密钥文件，并返回可回显给维护者的中文失败诊断（绝不回显或记录密钥原文）。
    /// </summary>
    public static bool TryReadFile(
        string? filePath,
        out string? secret,
        out string error,
        ILogger? logger = null,
        string? label = null)
    {
        secret = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "未配置密钥文件路径";
            return false;
        }

        var resolvedPath = filePath.Trim();
        var tag = string.IsNullOrWhiteSpace(label) ? "SecretFile" : label;

        try
        {
            if (!File.Exists(resolvedPath))
            {
                logger?.Warning("密钥文件不存在，跳过文件读取: Label={Label}, Path={Path}", tag, resolvedPath);
                error = "密钥文件不存在";
                return false;
            }

            using var stream = new FileStream(
                resolvedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);

            var buffer = new byte[MaxSecretBytes + 1];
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

            if (totalRead > MaxSecretBytes)
            {
                logger?.Warning(
                    "密钥文件体积超过上限（{MaxBytes} 字节），已拒绝读取: Label={Label}, Path={Path}",
                    MaxSecretBytes, tag, resolvedPath);
                error = $"密钥文件体积超过上限（{MaxSecretBytes} 字节）";
                return false;
            }

            var content = Encoding.UTF8.GetString(buffer, 0, totalRead).Trim();
            if (string.IsNullOrWhiteSpace(content))
            {
                logger?.Warning("密钥文件内容为空，跳过文件读取: Label={Label}, Path={Path}", tag, resolvedPath);
                error = "密钥文件内容为空";
                return false;
            }

            secret = content;
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            logger?.Warning(ex, "读取密钥文件权限不足: Label={Label}, Path={Path}", tag, resolvedPath);
            error = "无权限读取密钥文件";
            return false;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
        {
            logger?.Warning(ex, "读取密钥文件失败，跳过文件读取: Label={Label}, Path={Path}", tag, resolvedPath);
            error = $"读取密钥文件失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 将密钥安全原子覆写到指定路径（无 BOM UTF-8、限制 ≤ 4 KB、拒绝换行符、Linux/macOS 以 <c>0600</c> 权限创建临时文件并原子替换）。
    /// <para>任何路径下均绝不在日志或错误信息中输出密钥原文。</para>
    /// </summary>
    public static bool TryWriteFile(
        string? filePath,
        string? secret,
        out string error,
        ILogger? logger = null,
        string? label = null)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "未配置密钥文件路径";
            return false;
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            error = "密钥内容不能为空";
            return false;
        }

        var normalized = secret.Trim();
        if (normalized.Contains('\n') || normalized.Contains('\r'))
        {
            error = "密钥内容不能包含换行符";
            return false;
        }

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var payload = encoding.GetBytes(normalized);
        if (payload.Length > MaxSecretBytes)
        {
            error = $"密钥内容超过上限（{MaxSecretBytes} 字节）";
            return false;
        }

        var resolvedPath = filePath.Trim();
        var tag = string.IsNullOrWhiteSpace(label) ? "SecretFile" : label;
        string? tempPath = null;

        try
        {
            var directory = Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                if (!OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(
                        directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                else
                {
                    Directory.CreateDirectory(directory);
                }
            }

            tempPath = $"{resolvedPath}.{Guid.NewGuid():N}.tmp";
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };

            if (!OperatingSystem.IsWindows())
            {
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(tempPath, streamOptions))
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, resolvedPath, overwrite: true);
            tempPath = null;

            logger?.Info("🔐 密钥文件已原子覆写: Label={Label}, Path={Path}, Length={Length}",
                tag, resolvedPath, normalized.Length);
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            logger?.Warning(ex, "覆写密钥文件权限不足: Label={Label}, Path={Path}", tag, resolvedPath);
            error = "无权限写入密钥文件";
            return false;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
        {
            logger?.Warning(ex, "覆写密钥文件失败: Label={Label}, Path={Path}", tag, resolvedPath);
            error = $"覆写密钥文件失败：{ex.Message}";
            return false;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // 临时文件清理失败不掩盖原始错误
                }
            }
        }
    }
}
