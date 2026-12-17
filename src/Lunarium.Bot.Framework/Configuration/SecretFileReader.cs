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
        string? label = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var resolvedPath = filePath.Trim();
        var tag = string.IsNullOrWhiteSpace(label) ? "SecretFile" : label;

        try
        {
            if (!File.Exists(resolvedPath))
            {
                logger?.Warning("密钥文件不存在，跳过文件读取: Label={Label}, Path={Path}", tag, resolvedPath);
                return null;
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
                return null;
            }

            var content = Encoding.UTF8.GetString(buffer, 0, totalRead).Trim();
            if (string.IsNullOrWhiteSpace(content))
            {
                logger?.Warning("密钥文件内容为空，跳过文件读取: Label={Label}, Path={Path}", tag, resolvedPath);
                return null;
            }

            return content;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            logger?.Warning(ex, "读取密钥文件失败，跳过文件读取: Label={Label}, Path={Path}", tag, resolvedPath);
            return null;
        }
    }
}
