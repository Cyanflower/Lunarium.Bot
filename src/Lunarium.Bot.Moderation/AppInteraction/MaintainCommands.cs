using System.Text;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Moderation.InteractionSession;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Common;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.Moderation.AppInteraction;

/// <summary>
/// <c>/维护</c> 部署运维命令：本服务器风控配置编辑（<c>GuildConfigs</c>）、运行期 AI API Key 设置/清除、状态频道入口按钮及 AI 预审状态查询。
/// <para>
/// <c>编辑配置</c> 按 <see cref="StaffGuard.ValidateConfigEditorAsync"/> 鉴权（已有配置受 <c>StaffCommandChannelId</c> 收窄，公开展示面板便于监督）；
/// AI 密钥与状态命令仅限部署者/维护者（<see cref="StaffGuard.ValidateMaintainerAsync"/>），不受频道收窄限制。
/// </para>
/// </summary>
[Group("维护", "维护配置命令")]
public sealed class MaintainCommands : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly SessionManager _sessionManager;
    private readonly IAiKeyConfigurator _aiKeyConfigurator;
    private readonly IAiKeyProvider _aiKeyProvider;

    public MaintainCommands(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        SessionManager sessionManager,
        IAiKeyConfigurator aiKeyConfigurator,
        IAiKeyProvider aiKeyProvider)
    {
        _logger = logger.ForContext("AppInteraction.MaintainCommands");
        _configLoader = configLoader;
        _sessionManager = sessionManager;
        _aiKeyConfigurator = aiKeyConfigurator;
        _aiKeyProvider = aiKeyProvider;
    }

    /// <summary>打开本服务器风控配置编辑/预览面板（仅限修改当前服务器的 GuildConfigs）。</summary>
    [SlashCommand("编辑配置", "查看、添加或修改 Bot 在本服务器的风控配置")]
    public async Task EditConfigAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            var failure = await StaffGuard.ValidateConfigEditorAsync(Context, _configLoader);
            if (failure is not null)
            {
                track.Warning("编辑配置权限校验未通过: GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                    Context.Guild?.Id, Context.Channel?.Id, Context.User.Id);
                await RespondAsync(components: failure, ephemeral: true);
                return;
            }

            var guild = Context.Guild!;
            var isNew = !_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var existing);
            var allowModify = _configLoader.Value.DeployerConfig.AllowModifyByInteraction;
            var draft = isNew ? new GuildConfig() : existing!.GetDeepCopy();

            if (!allowModify)
            {
                track.Info("打开只读配置预览: GuildId={GuildId}, UserId={UserId}, IsNew={IsNew}",
                    guild.Id, Context.User.Id, isNew);

                var preview = ModerationConfigEditorSession.RenderReadOnlyPreview(
                    guild.Id,
                    guild.Name,
                    draft,
                    isNew);

                // 故意公开回复在频道内以便监督管理操作（遵循 project_style.md §4.4）；禁用提及避免刷屏。
                await RespondAsync(components: preview, allowedMentions: AllowedMentions.None);
                return;
            }

            var context = new ModerationConfigEditorContext(
                guild.Id,
                guild.Name,
                draft,
                isNew,
                AllowModify: true);

            var session = _sessionManager.Register<ModerationConfigEditorSession>(
                context,
                Context.User.Id.ToString());

            track.Info("配置编辑会话已创建: GuildId={GuildId}, UserId={UserId}, IsNew={IsNew}, SessionId={SessionId}",
                guild.Id, Context.User.Id, isNew, session.SessionId);

            await RespondAsync(components: session.Render(), allowedMentions: AllowedMentions.None);
        }
        catch (Exception ex)
        {
            track.Error(ex, "打开风控配置编辑面板异常: GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}",
                Context.Guild?.Id, Context.Channel?.Id, Context.User.Id);
        }
    }

    /// <summary>在进程内存中设置 AI API Key。不落盘、不写环境变量，重启后自动失效。</summary>
    [SlashCommand("设置ai密钥", "在进程内存中设置 AI API Key（重启后失效，不影响密钥文件与环境变量）")]
    public async Task SetAiKeyAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "设置ai密钥"))
            {
                return;
            }

            await RespondWithModalAsync(CreateAiKeyModal());

            track.Info("已打开 AI 密钥设置模态窗: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
        catch (Exception ex)
        {
            track.Error(ex, "打开 AI 密钥设置模态窗异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    /// <summary>运维日志频道密钥输入消息上的按钮：仅部署者/维护者可打开设置模态窗，其他人只收到 ephemeral 拒绝。</summary>
    [ComponentInteraction(ModerationAiKeyEntry.CustomIdString, ignoreGroupNames: true)]
    public async Task AiKeyEntryButtonAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "ai密钥入口按钮"))
            {
                return;
            }

            await RespondWithModalAsync(CreateAiKeyModal());

            track.Info("已通过按钮打开 AI 密钥设置模态窗: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理 AI 密钥入口按钮异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    /// <summary>清除运行期设置的 Key；密钥文件与环境变量不受影响。</summary>
    [SlashCommand("清除ai密钥", "清除运行期设置的 AI API Key（密钥文件与环境变量不受影响）")]
    public async Task ClearAiKeyAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "清除ai密钥"))
            {
                return;
            }

            var hadRuntimeKey = _aiKeyConfigurator.HasRuntimeKey;
            _aiKeyConfigurator.SetApiKey(null);
            var fallbackSource = _aiKeyProvider.GetActiveKeySource();

            track.Info("运行期 AI 密钥已清除: HadRuntimeKey={HadRuntimeKey}, FallbackSource={FallbackSource}, GuildId={GuildId}, UserId={UserId}",
                hadRuntimeKey, fallbackSource, Context.Guild?.Id, Context.User.Id);

            await RespondAsync(
                components: MessagePrefab.OperateSuccess(FormatClearKeyResult(hadRuntimeKey, fallbackSource)),
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "清除 AI 密钥异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    /// <summary>只读查询当前 AI 预审配置与密钥来源状态（绝不回显密钥本身）。</summary>
    [SlashCommand("ai状态", "查看当前 AI 预审配置与密钥可用状态（不回显密钥内容）")]
    public async Task AiStatusAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "查看ai状态"))
            {
                return;
            }

            var aiConfig = _configLoader.Value.AiConfig;
            var activeSource = _aiKeyProvider.GetActiveKeySource();
            var hasFileKey = SecretFileReader.ReadFile(aiConfig.ApiKeyFile) is not null;
            var hasEnvKey = !string.IsNullOrWhiteSpace(aiConfig.ApiKeyEnvironmentVariable)
                            && EnvVar.Get(aiConfig.ApiKeyEnvironmentVariable) is not null;

            var card = BuildAiStatusCard(
                aiConfig: aiConfig,
                activeSource: activeSource,
                hasReadableFileKey: hasFileKey,
                hasEnvKey: hasEnvKey);

            track.Info("查询 AI 预审状态: Enabled={Enable}, ActiveSource={Source}, HasRuntimeKey={HasRuntimeKey}, GuildId={GuildId}, UserId={UserId}",
                aiConfig.Enabled, activeSource, _aiKeyConfigurator.HasRuntimeKey, Context.Guild?.Id, Context.User.Id);

            await RespondAsync(components: card, allowedMentions: AllowedMentions.None, ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "查询 AI 预审状态异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [ModalInteraction(ModerationAiKeyModal.CustomId, ignoreGroupNames: true)]
    public async Task SetAiKeyModalAsync(ModerationAiKeyModal modal)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "设置ai密钥(模态窗)"))
            {
                return;
            }

            if (Context.Interaction is not SocketModal socketModal)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是模态窗交互"), ephemeral: true);
                return;
            }

            var key = socketModal.Data.Components
                .FirstOrDefault(component => component.CustomId == ModerationAiKeyModal.KeyField)?.Value?.Trim();

            if (string.IsNullOrWhiteSpace(key))
            {
                await RespondAsync(components: MessagePrefab.AnyFail("API Key 不能为空", "### 输入无效"), ephemeral: true);
                return;
            }

            _aiKeyConfigurator.SetApiKey(key);

            // 只记录长度，绝不记录 Key 本身
            track.Info("AI API Key 已在运行期设置: Length={Length}, GuildId={GuildId}, UserId={UserId}",
                key.Length, Context.Guild?.Id, Context.User.Id);

            var content = FormatSetKeySuccessMessage(key.Length, _configLoader.Value.AiConfig.Enabled);

            // 来自运维频道密钥输入消息时，把原消息原地改成"已输入"；来自斜杠命令时用 ephemeral 回执
            if (socketModal.Message is not null)
            {
                await socketModal.UpdateAsync(message => message.Components = MessagePrefab.AfterEntryKey(content));
            }
            else
            {
                await RespondAsync(
                    components: MessagePrefab.OperateSuccess(content),
                    ephemeral: true);
            }
        }
        catch (Exception ex)
        {
            track.Error(ex, "设置 AI 密钥异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    /// <summary>校验当前用户是否是部署者/维护者；失败时已发送 ephemeral 回执。</summary>
    private async Task<bool> EnsureMaintainerAsync(TrackScope track, string action)
    {
        var failure = await StaffGuard.ValidateMaintainerAsync(Context, _configLoader);
        if (failure is null)
        {
            return true;
        }

        track.Warning("鉴权未通过: Action={Action}, GuildId={GuildId}, UserId={UserId}",
            action, Context.Guild?.Id, Context.User.Id);
        await RespondAsync(components: failure, ephemeral: true);
        return false;
    }

    internal static string FormatSetKeySuccessMessage(int keyLength, bool aiEnabled)
    {
        var baseLine = $"AI API Key 已设置（{keyLength} 字符），仅当前进程有效。";
        return aiEnabled
            ? baseLine
            : $"{baseLine}\n注意：当前配置中 `AiConfig.Enabled = false`，开启后才会实际调用 AI 预审。";
    }

    internal static string FormatClearKeyResult(bool hadRuntimeKey, AiKeySource fallbackSource)
    {
        var fallbackLabel = fallbackSource switch
        {
            AiKeySource.ExplicitOption => "显式配置",
            AiKeySource.SecretFile => "密钥文件",
            AiKeySource.EnvironmentVariable => "环境变量",
            _ => null,
        };

        if (hadRuntimeKey)
        {
            return fallbackLabel is not null
                ? $"已清除运行期设置的 AI API Key，当前已回落至{fallbackLabel}中的 Key（AI 预审仍可用）。"
                : "已清除运行期设置的 AI API Key；当前未检测到可用密钥文件或环境变量，AI 预审将自动降级转人工。";
        }

        return fallbackLabel is not null
            ? $"当前没有运行期设置的 AI API Key（当前使用{fallbackLabel}中的 Key，AI 预审可用）。"
            : "当前没有运行期设置的 AI API Key，且未检测到可用密钥文件或环境变量（AI 预审将自动降级转人工）。";
    }

    internal static MessageComponent BuildAiStatusCard(
        AiConfig aiConfig,
        AiKeySource activeSource,
        bool hasReadableFileKey,
        bool hasEnvKey)
    {
        var envVarName = string.IsNullOrWhiteSpace(aiConfig.ApiKeyEnvironmentVariable)
            ? "(未指定)"
            : aiConfig.ApiKeyEnvironmentVariable;
        var hasFilePath = !string.IsNullOrWhiteSpace(aiConfig.ApiKeyFile);

        string keyStatus = activeSource switch
        {
            AiKeySource.ExplicitOption => "显式配置（`AiOptions.ApiKey`，优先级最高）",
            AiKeySource.Runtime => (hasReadableFileKey, hasEnvKey) switch
            {
                (true, _) => "运行期已覆盖（重启后将回落到 `AiConfig.ApiKeyFile`）",
                (false, true) => $"运行期已覆盖（重启后将回落到环境变量 `{envVarName}`）",
                _ => "运行期已设置（未检测到可读密钥文件或环境变量，重启后失效）",
            },
            AiKeySource.SecretFile => "密钥文件（`AiConfig.ApiKeyFile`）",
            AiKeySource.EnvironmentVariable => $"环境变量 `{envVarName}`",
            _ => hasFilePath
                ? $"未配置（`ApiKeyFile` 不可读且环境变量 `{envVarName}` 与运行期均未设置）"
                : $"未配置（密钥文件、环境变量 `{envVarName}` 与运行期均未设置）",
        };

        var isAvailable = activeSource != AiKeySource.None;
        var runtimeBehavior = !aiConfig.Enabled
            ? "已关闭，触发事件直接转人工审批"
            : isAvailable
                ? "正常执行 AI 预审"
                : "缺少密钥，自动降级转人工审批";

        var sb = new StringBuilder();
        sb.AppendLine($"- 预审开关: **{(aiConfig.Enabled ? "已启用" : "已关闭")}**");
        sb.AppendLine($"- 模型 / 思考力度: `{aiConfig.DefaultModel}` / `{aiConfig.ReasoningEffort}`");
        sb.AppendLine($"- 接口地址 / 超时: `{aiConfig.BaseUrl}` / `{aiConfig.RequestTimeoutSeconds}s`（重试 {aiConfig.MaxRetries} 次）");
        sb.AppendLine($"- 密钥来源: {keyStatus}");
        sb.Append($"- 当前行为: **{runtimeBehavior}**");

        return aiConfig.Enabled && isAvailable
            ? MessagePrefab.AnySuccess(sb.ToString(), "### 🤖 AI 预审状态")
            : MessagePrefab.AnyNotifier(sb.ToString(), "### 🤖 AI 预审状态");
    }

    private static Modal CreateAiKeyModal()
    {
        return new ModalBuilder()
            .WithTitle("设置 AI API Key")
            .WithCustomId(ModerationAiKeyModal.CustomId)
            .AddTextInput(
                label: "API Key",
                customId: ModerationAiKeyModal.KeyField,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 512,
                required: true,
                description: "仅保存在进程内存，重启后自动失效")
            .Build();
    }
}

/// <summary>运维日志频道密钥输入消息的按钮标识（<c>scope:action:session</c>）。</summary>
public static class ModerationAiKeyEntry
{
    public const string CustomIdString = "mod:aikey:entry";

    public static CustomId ButtonCustomId => new("mod", "aikey", "entry");
}

/// <summary>
///     InteractionService 要求 <c>[ModalInteraction]</c> 方法的最后一个参数实现 <see cref="IModal"/>。
///     这里仅用于满足该契约；实际字段值由 <see cref="MaintainCommands"/> 从 <c>modal.Data.Components</c> 读取。
/// </summary>
public sealed class ModerationAiKeyModal : IModal
{
    public const string CustomId = "mod-ai-key-set";
    public const string KeyField = "key";

    public string Title => "设置 AI API Key";
}
