using System.ComponentModel.DataAnnotations;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Common;
using Lunarium.Logging;

namespace Lunarium.Bot.Framework.Configuration;

/// <summary>
/// 全局部署者、Bot 登录凭据来源与运维通知配置（各 Bot 共享，不区分服务器）。
/// <para>
/// <see cref="DeployerIds"/> 与 <see cref="PrimaryMaintainerId"/> 通过 <see cref="GetMaintainerIds"/>
/// 共同构成维护侧鉴权集合；<see cref="PrimaryMaintainerId"/> 额外作为重连/告警私信联系对象。
/// 两者均允许在本地开发时将 <see cref="PrimaryMaintainerId"/> 或 <see cref="LogChannelId"/> 置为 <c>0</c>（静默跳过通知）。
/// </para>
/// <para>
/// Discord Bot Token 不得直接写入配置文件，须通过 <see cref="BotTokenFile"/>（绝对路径独立密钥文件，优先读取）
/// 或 <see cref="BotTokenEnvVar"/> / 各 Bot 默认环境变量提供。
/// </para>
/// </summary>
public sealed class DeployerConfig : IValidatableObject
{
    /// <summary>部署者/维护者用户 ID 列表（允许为空，元素不得为 0）。</summary>
    public List<ulong> DeployerIds { get; set; } = [];

    /// <summary>主维护者用户 ID（纳入维护侧鉴权，并用于重连私信/@提及；0 表示不发送私信）。</summary>
    public ulong PrimaryMaintainerId { get; set; }

    /// <summary>全局运维/上线状态通知频道 ID（上线通知、运行期密钥入口卡片等；0 表示不发送）。</summary>
    public ulong LogChannelId { get; set; }

    /// <summary>
    /// 是否允许通过 Discord 交互（斜杠命令/按钮）修改业务配置并写回文件。
    /// <para>默认 <c>false</c>：配置以手工编辑为准。</para>
    /// </summary>
    public bool AllowModifyByInteraction { get; set; }

    /// <summary>
    /// 可选：存放 Discord Bot Token 的独立密钥文件绝对路径（优先读取，限制 ≤ 4 KB 并自动 Trim；绝不将密钥原文写入配置文件）。
    /// <para>文件不存在或无法读取时记录 Warning 并自动回落到环境变量。</para>
    /// </summary>
    public string? BotTokenFile { get; set; }

    /// <summary>
    /// 可选：密钥文件未配置或不可用时回落的环境变量名（留空时由各 Bot 使用默认环境变量名，例如 <c>TICKET_BOT_TOKEN</c>）。
    /// </summary>
    public string? BotTokenEnvVar { get; set; }

    /// <summary>返回合并后的完整维护者鉴权集合（<see cref="DeployerIds"/> + 非零 <see cref="PrimaryMaintainerId"/>）。</summary>
    public HashSet<ulong> GetMaintainerIds() => MaintainerIds.Build(DeployerIds, PrimaryMaintainerId);

    /// <summary>
    /// 按「<see cref="BotTokenFile"/> → 环境变量」顺序解析 Discord Bot Token；均不可用时返回 <see langword="null"/>。
    /// </summary>
    public string? ResolveBotToken(string? fallbackEnvVar = null, ILogger? logger = null)
    {
        var effectiveEnvVar = string.IsNullOrWhiteSpace(BotTokenEnvVar)
            ? fallbackEnvVar?.Trim()
            : BotTokenEnvVar.Trim();

        return SecretFileReader.ReadSecret(
            BotTokenFile,
            effectiveEnvVar,
            logger,
            "DeployerConfig.BotTokenFile");
    }

    /// <summary>
    /// 按「<see cref="BotTokenFile"/> → 环境变量」顺序解析必填的 Discord Bot Token，
    /// 成功时仅记录凭据来源（绝不记录原文），两者均不可用时抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    public string ResolveRequiredBotToken(string fallbackEnvVar, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackEnvVar);

        var trimmedFile = string.IsNullOrWhiteSpace(BotTokenFile) ? null : BotTokenFile.Trim();
        var effectiveEnvVar = string.IsNullOrWhiteSpace(BotTokenEnvVar)
            ? fallbackEnvVar.Trim()
            : BotTokenEnvVar.Trim();

        if (trimmedFile is not null)
        {
            var fromFile = SecretFileReader.ReadFile(trimmedFile, logger, "DeployerConfig.BotTokenFile");
            if (fromFile is not null)
            {
                logger?.Info("🔑 Bot Token 来源: 密钥文件 ({Path})", trimmedFile);
                return fromFile;
            }
        }

        var fromEnv = EnvVar.Get(effectiveEnvVar)?.Value;
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            logger?.Info("🔑 Bot Token 来源: 环境变量 ({EnvVar})", effectiveEnvVar);
            return fromEnv;
        }

        if (trimmedFile is not null)
        {
            throw new InvalidOperationException(
                $"未找到 Discord Bot Token：密钥文件 '{trimmedFile}' 不可用，且环境变量 '{effectiveEnvVar}' 未设置或为空。");
        }

        throw new InvalidOperationException(
            $"未找到 Discord Bot Token：未配置 DeployerConfig.BotTokenFile，且环境变量 '{effectiveEnvVar}' 未设置或为空。");
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var result in ConfigValidation.CheckIdList(DeployerIds, nameof(DeployerIds)))
        {
            yield return result;
        }

        if (!string.IsNullOrWhiteSpace(BotTokenFile) && !Path.IsPathFullyQualified(BotTokenFile.Trim()))
        {
            yield return new ValidationResult(
                $"必须是绝对路径，当前值为 '{BotTokenFile}'",
                [nameof(BotTokenFile)]);
        }
    }
}
