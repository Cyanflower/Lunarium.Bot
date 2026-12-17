using System.Text;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Common.UID;
using Lunarium.Logging;
using Microsoft.Extensions.Options;

namespace Lunarium.Bot.Moderation.AppInteraction;

/// <summary>
/// <c>/维护</c> 部署运维命令：运行期 AI API Key 设置/清除、状态频道入口按钮及 AI 预审状态查询。
/// <para>
/// 全部交互仅限部署者/维护者（<see cref="StaffGuard.ValidateMaintainerAsync"/>），不受管理命令频道收窄限制，
/// 以便在全局状态频道中跨服务器点击密钥输入按钮。
/// </para>
/// </summary>
[Group("维护", "维护配置命令")]
public sealed class MaintainCommands : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ILogger _logger;
    private readonly ConfigLoader<ModerationConfig> _configLoader;
    private readonly IAiKeyConfigurator _aiKeyConfigurator;
    private readonly IAiAgentRunner _agentRunner;
    private readonly IOptionsMonitor<AiOptions> _aiOptions;

    public MaintainCommands(
        ILogger logger,
        ConfigLoader<ModerationConfig> configLoader,
        IAiKeyConfigurator aiKeyConfigurator,
        IAiAgentRunner agentRunner,
        IOptionsMonitor<AiOptions> aiOptions)
    {
        _logger = logger.ForContext("AppInteraction.MaintainCommands");
        _configLoader = configLoader;
        _aiKeyConfigurator = aiKeyConfigurator;
        _agentRunner = agentRunner;
        _aiOptions = aiOptions;
    }

    /// <summary>在进程内存中设置 AI API Key。不落盘、不写环境变量，重启后自动失效。</summary>
    [SlashCommand("设置ai密钥", "在进程内存中设置 AI API Key（重启后失效，不影响环境变量）")]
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

    /// <summary>状态频道密钥输入消息上的按钮：仅部署者/维护者可打开设置模态窗，其他人只收到 ephemeral 拒绝。</summary>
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

    /// <summary>清除运行期设置的 Key；环境变量与 <see cref="AiOptions.ApiKey"/> 不受影响。</summary>
    [SlashCommand("清除ai密钥", "清除运行期设置的 AI API Key（环境变量不受影响）")]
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
            var stillAvailable = _agentRunner.IsAvailable;

            track.Info("运行期 AI 密钥已清除: HadRuntimeKey={HadRuntimeKey}, StillAvailable={StillAvailable}, GuildId={GuildId}, UserId={UserId}",
                hadRuntimeKey, stillAvailable, Context.Guild?.Id, Context.User.Id);

            await RespondAsync(
                components: MessagePrefab.OperateSuccess(FormatClearKeyResult(hadRuntimeKey, stillAvailable)),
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

            var deployer = _configLoader.Value.DeployerConfig;
            var options = _aiOptions.CurrentValue;
            var hasEnvKey = !string.IsNullOrWhiteSpace(options.ApiKeyEnvironmentVariable)
                            && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(options.ApiKeyEnvironmentVariable));

            var card = BuildAiStatusCard(
                deployer: deployer,
                options: options,
                hasRuntimeKey: _aiKeyConfigurator.HasRuntimeKey,
                isAvailable: _agentRunner.IsAvailable,
                hasEnvKey: hasEnvKey);

            track.Info("查询 AI 预审状态: EnableAiTriage={Enable}, IsAvailable={Available}, HasRuntimeKey={HasRuntimeKey}, GuildId={GuildId}, UserId={UserId}",
                deployer.EnableAiTriage, _agentRunner.IsAvailable, _aiKeyConfigurator.HasRuntimeKey, Context.Guild?.Id, Context.User.Id);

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

            var content = FormatSetKeySuccessMessage(key.Length, _configLoader.Value.DeployerConfig.EnableAiTriage);

            // 来自状态频道密钥输入消息时，把原消息原地改成"已输入"；来自斜杠命令时用 ephemeral 回执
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

    internal static string FormatSetKeySuccessMessage(int keyLength, bool enableAiTriage)
    {
        var baseLine = $"AI API Key 已设置（{keyLength} 字符），仅当前进程有效。";
        return enableAiTriage
            ? baseLine
            : $"{baseLine}\n注意：当前配置中 `DeployerConfig.EnableAiTriage = false`，开启后才会实际调用 AI 预审。";
    }

    internal static string FormatClearKeyResult(bool hadRuntimeKey, bool stillAvailable)
    {
        if (hadRuntimeKey)
        {
            return stillAvailable
                ? "已清除运行期设置的 AI API Key，当前已回落至环境变量/配置中的 Key（AI 预审仍可用）。"
                : "已清除运行期设置的 AI API Key；当前未检测到可用环境变量 Key，AI 预审将自动降级转人工。";
        }

        return stillAvailable
            ? "当前没有运行期设置的 AI API Key（当前使用环境变量/配置中的 Key，AI 预审可用）。"
            : "当前没有运行期设置的 AI API Key，且未检测到可用环境变量 Key（AI 预审将自动降级转人工）。";
    }

    internal static MessageComponent BuildAiStatusCard(
        DeployerConfig deployer,
        AiOptions options,
        bool hasRuntimeKey,
        bool isAvailable,
        bool hasEnvKey)
    {
        var envVarName = string.IsNullOrWhiteSpace(options.ApiKeyEnvironmentVariable)
            ? "(未指定)"
            : options.ApiKeyEnvironmentVariable;

        string keyStatus;
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            keyStatus = "显式配置（`AiOptions.ApiKey`，优先级最高）";
        }
        else if (hasRuntimeKey)
        {
            keyStatus = hasEnvKey
                ? $"运行期已覆盖（重启后将回落到环境变量 `{envVarName}`）"
                : $"运行期已设置（未检测到环境变量 `{envVarName}`，重启后失效）";
        }
        else if (isAvailable)
        {
            keyStatus = $"环境变量 `{envVarName}`";
        }
        else
        {
            keyStatus = $"未配置（环境变量 `{envVarName}` 与运行期均未设置）";
        }

        var runtimeBehavior = !deployer.EnableAiTriage
            ? "已关闭，触发事件直接转人工审批"
            : isAvailable
                ? "正常执行 AI 预审"
                : "缺少密钥，自动降级转人工审批";

        var sb = new StringBuilder();
        sb.AppendLine($"- 预审开关: **{(deployer.EnableAiTriage ? "已启用" : "已关闭")}**");
        sb.AppendLine($"- 模型 / 思考力度: `{deployer.AiModel}` / `{deployer.AiReasoningEffort}`");
        sb.AppendLine($"- 接口地址: `{options.BaseUrl}`");
        sb.AppendLine($"- 密钥来源: {keyStatus}");
        sb.Append($"- 当前行为: **{runtimeBehavior}**");

        return deployer.EnableAiTriage && isAvailable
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

/// <summary>状态频道密钥输入消息的按钮标识（<c>scope:action:session</c>）。</summary>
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
