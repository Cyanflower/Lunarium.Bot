using Lunarium.Bot.Framework;
using Lunarium.Logging;

namespace Lunarium.Bot.AI.Interaction;

/// <summary>
/// 通用启动缺 Key 提示器：当 <see cref="AiConfig.Enabled"/> 为 <see langword="true"/> 且当前无可用 API Key 时，
/// 向 <see cref="Framework.Configuration.DeployerConfig.LogChannelId"/> 发送带按钮的输入入口卡片。
/// </summary>
public sealed class AiKeyEntryNotifier
{
    public const string DefaultPrompt =
        "AI 功能需要 API Key。仅部署者/维护者可点击下方按钮输入；密钥只保存在进程内存中，重启后会自动回落到密钥文件或环境变量。";

    private readonly ILogger _logger;
    private readonly IAiConfigStore _configStore;
    private readonly IAiKeyProvider _keyProvider;
    private readonly Notifier _notifier;

    public AiKeyEntryNotifier(
        ILogger logger,
        IAiConfigStore configStore,
        IAiKeyProvider keyProvider,
        Notifier notifier)
    {
        _logger = logger.ForContext("AppInteraction.AiKeyEntryNotifier");
        _configStore = configStore;
        _keyProvider = keyProvider;
        _notifier = notifier;
    }

    /// <summary>若 AI 已启用但缺少可用密钥，则向运维日志频道发送密钥输入按钮（<c>LogChannelId == 0</c> 时静默跳过）。</summary>
    public async Task NotifyIfKeyMissingAsync(string? prompt = null)
    {
        var aiConfig = _configStore.CurrentAiConfig;
        if (!aiConfig.Enabled)
        {
            return;
        }

        if (_keyProvider.GetActiveKeySource() != AiKeySource.None)
        {
            return;
        }

        var logChannelId = _configStore.CurrentDeployerConfig.LogChannelId;
        if (logChannelId == 0)
        {
            _logger.Info("AI 已启用但缺少密钥，LogChannelId 未配置（0），跳过发送运维频道密钥入口卡片");
            return;
        }

        await _notifier.SendKeyEntryMessageAsync(
            logChannelId,
            AiMaintenanceIds.KeyEntryButtonCustomId,
            string.IsNullOrWhiteSpace(prompt) ? DefaultPrompt : prompt);
    }
}
