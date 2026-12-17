using System.Globalization;
using System.Text;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Common;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.AI.Interaction;

/// <summary>
/// 通用 LLM 运行配置与密钥维护交互模块（顶层命令组 <c>/llm配置</c>）。
/// <para>
/// 全部斜杠命令与组件/模态交互均严格限定维护者集合（<see cref="DeployerConfig.GetMaintainerIds"/>），
/// 写盘类操作（<c>编辑</c> 应用、<c>覆盖密钥</c>）额外受 <see cref="DeployerConfig.AllowModifyByInteraction"/> 门控；
/// 任何日志与 Discord 回复中均绝不出现 API Key 明文。
/// </para>
/// </summary>
[Group(AiMaintenanceIds.SlashGroupName, "LLM 运行配置与密钥维护")]
public sealed class AiMaintenanceModule : InteractionModuleBase<SocketInteractionContext>
{
    internal const string FieldBaseUrl = "baseUrl";
    internal const string FieldDefaultModel = "defaultModel";
    internal const string FieldReasoningEffort = "reasoningEffort";
    internal const string FieldTimeoutSeconds = "timeoutSeconds";
    internal const string FieldMaxRetries = "maxRetries";

    private readonly ILogger _logger;
    private readonly ILogger _audit;
    private readonly IAiConfigStore _configStore;
    private readonly SessionManager _sessionManager;
    private readonly IAiKeyConfigurator _aiKeyConfigurator;
    private readonly IAiKeyProvider _aiKeyProvider;

    public AiMaintenanceModule(
        ILogger logger,
        IAiConfigStore configStore,
        SessionManager sessionManager,
        IAiKeyConfigurator aiKeyConfigurator,
        IAiKeyProvider aiKeyProvider)
    {
        _logger = logger.ForContext("AppInteraction.AiMaintenance");
        _audit = logger.ForContext("Audit.AiMaintenance");
        _configStore = configStore;
        _sessionManager = sessionManager;
        _aiKeyConfigurator = aiKeyConfigurator;
        _aiKeyProvider = aiKeyProvider;
    }

    [SlashCommand("编辑", "查看或修改 LLM 运行配置（即时热生效，不含密钥文件路径）")]
    public async Task EditConfigAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "llm配置 编辑"))
            {
                return;
            }

            var aiConfig = _configStore.CurrentAiConfig.GetDeepCopy();
            var activeSource = _aiKeyProvider.GetActiveKeySource();
            var allowModify = _configStore.CurrentDeployerConfig.AllowModifyByInteraction;

            if (!allowModify)
            {
                track.Info("打开 LLM 只读配置预览: GuildId={GuildId}, UserId={UserId}",
                    Context.Guild?.Id, Context.User.Id);
                var preview = AiConfigEditorSession.RenderReadOnlyPreview(aiConfig, activeSource);
                await RespondAsync(components: preview, allowedMentions: AllowedMentions.None);
                return;
            }

            var context = new AiConfigEditorContext(aiConfig, activeSource, AllowModify: true);
            var session = _sessionManager.Register<AiConfigEditorSession>(context, Context.User.Id.ToString());

            track.Info("LLM 配置编辑会话已创建: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                Context.Guild?.Id, Context.User.Id, session.SessionId);

            await RespondAsync(components: session.Render(), allowedMentions: AllowedMentions.None);
        }
        catch (Exception ex)
        {
            track.Error(ex, "打开 LLM 配置编辑面板异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [SlashCommand("状态", "查看当前 LLM 运行配置与密钥可用状态（不回显密钥内容）")]
    public async Task StatusAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "llm配置 状态"))
            {
                return;
            }

            var aiConfig = _configStore.CurrentAiConfig;
            var activeSource = _aiKeyProvider.GetActiveKeySource();
            var hasFileKey = SecretFileReader.ReadFile(aiConfig.ApiKeyFile) is not null;
            var hasEnvKey = !string.IsNullOrWhiteSpace(aiConfig.ApiKeyEnvironmentVariable)
                            && EnvVar.Get(aiConfig.ApiKeyEnvironmentVariable) is not null;

            var card = BuildStatusCard(aiConfig, activeSource, hasFileKey, hasEnvKey);

            track.Info("查询 LLM 运行状态: Enabled={Enabled}, ActiveSource={Source}, HasRuntimeKey={HasRuntimeKey}, GuildId={GuildId}, UserId={UserId}",
                aiConfig.Enabled, activeSource, _aiKeyConfigurator.HasRuntimeKey, Context.Guild?.Id, Context.User.Id);

            await RespondAsync(components: card, allowedMentions: AllowedMentions.None, ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "查询 LLM 运行状态异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [SlashCommand("设置密钥", "在进程内存中设置 AI API Key（重启后失效，不影响密钥文件与环境变量）")]
    public async Task SetKeyAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "llm配置 设置密钥"))
            {
                return;
            }

            await RespondWithModalAsync(CreateSetKeyModal());
            track.Info("已打开运行期 AI 密钥设置模态窗: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
        catch (Exception ex)
        {
            track.Error(ex, "打开运行期 AI 密钥设置模态窗异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [SlashCommand("清除密钥", "清除运行期内存 AI API Key（密钥文件与环境变量不受影响）")]
    public async Task ClearKeyAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "llm配置 清除密钥"))
            {
                return;
            }

            var hadRuntimeKey = _aiKeyConfigurator.HasRuntimeKey;
            _aiKeyConfigurator.SetApiKey(null);
            var fallbackSource = _aiKeyProvider.GetActiveKeySource();

            track.Info("运行期 AI 密钥已清除: HadRuntimeKey={HadRuntimeKey}, FallbackSource={FallbackSource}, GuildId={GuildId}, UserId={UserId}",
                hadRuntimeKey, fallbackSource, Context.Guild?.Id, Context.User.Id);
            _audit.Info("运行期 AI 密钥清除: ActorId={ActorId}, GuildId={GuildId}, HadRuntimeKey={HadRuntimeKey}, FallbackSource={FallbackSource}",
                Context.User.Id, Context.Guild?.Id, hadRuntimeKey, fallbackSource);

            await RespondAsync(
                components: MessagePrefab.OperateSuccess(FormatClearKeyResult(hadRuntimeKey, fallbackSource)),
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "清除运行期 AI 密钥异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [SlashCommand("重载密钥", "重新从 AiConfig.ApiKeyFile 读取密钥并立即生效")]
    public async Task ReloadKeyAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "llm配置 重载密钥"))
            {
                return;
            }

            var outcome = ExecuteReloadKey(_configStore, _aiKeyConfigurator, _aiKeyProvider, _logger);
            if (!outcome.Success)
            {
                track.Warning("从密钥文件重载 AI Key 失败: GuildId={GuildId}, UserId={UserId}, Reason={Reason}",
                    Context.Guild?.Id, Context.User.Id, outcome.Message);
                await RespondAsync(components: MessagePrefab.AnyFail(outcome.Message, "### 重载密钥失败"), ephemeral: true);
                return;
            }

            track.Info("已从密钥文件重载 AI Key: Length={Length}, ClearedRuntimeKey={Cleared}, ActiveSource={Source}, GuildId={GuildId}, UserId={UserId}",
                outcome.KeyLength, outcome.ClearedRuntimeKey, outcome.ActiveSource, Context.Guild?.Id, Context.User.Id);
            _audit.Info("AI 密钥文件重载成功: ActorId={ActorId}, GuildId={GuildId}, Length={Length}, ClearedRuntimeKey={Cleared}, ActiveSource={Source}",
                Context.User.Id, Context.Guild?.Id, outcome.KeyLength, outcome.ClearedRuntimeKey, outcome.ActiveSource);

            await RespondAsync(components: MessagePrefab.OperateSuccess(outcome.Message), ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "重载 AI 密钥文件异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [SlashCommand("覆盖密钥", "将新密钥原子覆写到 AiConfig.ApiKeyFile（需开启交互修改）")]
    public async Task OverwriteKeyAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "llm配置 覆盖密钥"))
            {
                return;
            }

            if (!_configStore.CurrentDeployerConfig.AllowModifyByInteraction)
            {
                track.Warning("覆盖 AI 密钥文件被拒绝（未开启交互修改）: GuildId={GuildId}, UserId={UserId}",
                    Context.Guild?.Id, Context.User.Id);
                await RespondAsync(
                    components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改（`DeployerConfig.AllowModifyByInteraction = false`）"),
                    ephemeral: true);
                return;
            }

            if (string.IsNullOrWhiteSpace(_configStore.CurrentAiConfig.ApiKeyFile))
            {
                await RespondAsync(
                    components: MessagePrefab.ConfigFail("未配置 `AiConfig.ApiKeyFile`，无法覆写密钥文件（请先在 `appsettings.json` 中指定路径）"),
                    ephemeral: true);
                return;
            }

            await RespondWithModalAsync(CreateOverwriteKeyModal());
            track.Info("已打开覆写 AI 密钥文件模态窗: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
        catch (Exception ex)
        {
            track.Error(ex, "打开覆写 AI 密钥文件模态窗异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [ComponentInteraction(AiMaintenanceIds.KeyEntryButtonCustomIdString, ignoreGroupNames: true)]
    public async Task KeyEntryButtonAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "ai密钥入口按钮"))
            {
                return;
            }

            await RespondWithModalAsync(CreateSetKeyModal());
            track.Info("已通过运维入口按钮打开 AI 密钥设置模态窗: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理 AI 密钥入口按钮异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [ModalInteraction(AiMaintenanceIds.KeySetModalCustomId, ignoreGroupNames: true)]
    public async Task SetKeyModalAsync(AiKeyInputModal modal)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "llm配置 设置密钥(模态窗)"))
            {
                return;
            }

            if (Context.Interaction is not SocketModal socketModal)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是模态窗交互"), ephemeral: true);
                return;
            }

            var key = socketModal.Data.Components
                .FirstOrDefault(component => component.CustomId == AiMaintenanceIds.KeyFieldCustomId)?.Value?.Trim();

            if (string.IsNullOrWhiteSpace(key))
            {
                await RespondAsync(components: MessagePrefab.AnyFail("API Key 不能为空", "### 输入无效"), ephemeral: true);
                return;
            }

            if (key.Contains('\n') || key.Contains('\r'))
            {
                await RespondAsync(components: MessagePrefab.AnyFail("API Key 不能包含换行符", "### 输入无效"), ephemeral: true);
                return;
            }

            _aiKeyConfigurator.SetApiKey(key);

            // 仅记录长度，绝不记录 Key 明文
            track.Info("AI API Key 已在运行期设置: Length={Length}, GuildId={GuildId}, UserId={UserId}",
                key.Length, Context.Guild?.Id, Context.User.Id);
            _audit.Info("运行期 AI 密钥已设置: ActorId={ActorId}, GuildId={GuildId}, Length={Length}",
                Context.User.Id, Context.Guild?.Id, key.Length);

            var content = FormatSetKeySuccessMessage(key.Length, _configStore.CurrentAiConfig.Enabled);
            if (socketModal.Message is not null)
            {
                await socketModal.UpdateAsync(message => message.Components = MessagePrefab.AfterEntryKey(content));
            }
            else
            {
                await RespondAsync(components: MessagePrefab.OperateSuccess(content), ephemeral: true);
            }
        }
        catch (Exception ex)
        {
            track.Error(ex, "设置运行期 AI 密钥异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [ModalInteraction(AiMaintenanceIds.KeyOverwriteModalCustomId, ignoreGroupNames: true)]
    public async Task OverwriteKeyModalAsync(AiKeyInputModal modal)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (!await EnsureMaintainerAsync(track, "llm配置 覆盖密钥(模态窗)"))
            {
                return;
            }

            if (Context.Interaction is not SocketModal socketModal)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是模态窗交互"), ephemeral: true);
                return;
            }

            var rawKey = socketModal.Data.Components
                .FirstOrDefault(component => component.CustomId == AiMaintenanceIds.KeyFieldCustomId)?.Value;

            var outcome = ExecuteOverwriteKey(_configStore, _aiKeyConfigurator, _aiKeyProvider, rawKey, _logger);
            if (!outcome.Success)
            {
                track.Warning("覆写 AI 密钥文件失败: GuildId={GuildId}, UserId={UserId}, Reason={Reason}",
                    Context.Guild?.Id, Context.User.Id, outcome.Message);
                await RespondAsync(components: MessagePrefab.AnyFail(outcome.Message, "### 覆盖密钥失败"), ephemeral: true);
                return;
            }

            track.Info("AI 密钥文件已覆写: Length={Length}, ClearedRuntimeKey={Cleared}, ActiveSource={Source}, GuildId={GuildId}, UserId={UserId}",
                outcome.KeyLength, outcome.ClearedRuntimeKey, outcome.ActiveSource, Context.Guild?.Id, Context.User.Id);
            _audit.Info("AI 密钥文件原子覆写成功: ActorId={ActorId}, GuildId={GuildId}, Length={Length}, ClearedRuntimeKey={Cleared}, ActiveSource={Source}",
                Context.User.Id, Context.Guild?.Id, outcome.KeyLength, outcome.ClearedRuntimeKey, outcome.ActiveSource);

            await RespondAsync(components: MessagePrefab.OperateSuccess(outcome.Message), ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "覆写 AI 密钥文件异常: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
        }
    }

    [ComponentInteraction("aicfg:*:*", ignoreGroupNames: true)]
    public async Task HandleConfigComponentAsync(string action, string sessionId)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (Context.Interaction is not SocketMessageComponent component)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是消息组件交互"), ephemeral: true);
                return;
            }

            if (!TryGetOwnedSession(track, action, sessionId, out var session, out var sessionError))
            {
                await RespondAsync(components: MessagePrefab.AuthFail(sessionError), ephemeral: true);
                return;
            }

            if (!await EnsureMaintainerAsync(track, $"aicfg:{action}"))
            {
                return;
            }

            if (session.IsFinished)
            {
                await RespondAsync(components: MessagePrefab.AnyNotifier("该 LLM 配置编辑会话已结束", "### 会话已结束"), ephemeral: true);
                return;
            }

            if (string.Equals(action, AiConfigEditorSession.ActionCancel, StringComparison.Ordinal))
            {
                if (!session.TryCancel())
                {
                    await RespondAsync(components: MessagePrefab.AnyNotifier("该会话正在应用或已结束", "### 会话已锁定"), ephemeral: true);
                    return;
                }

                track.Info("取消 LLM 配置编辑: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                    Context.Guild?.Id, Context.User.Id, session.SessionId);
                _sessionManager.TryRemove(session.SessionId);
                await UpdatePanelAsync(component, session);
                return;
            }

            if (!_configStore.CurrentDeployerConfig.AllowModifyByInteraction)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改"), ephemeral: true);
                return;
            }

            switch (action)
            {
                case AiConfigEditorSession.ActionEditParams:
                    var customId = new CustomId(AiMaintenanceIds.ConfigEditorScope, action, session.SessionId);
                    await RespondWithModalAsync(BuildParametersModal(customId, session.Snapshot));
                    return;

                case AiConfigEditorSession.ActionToggleEnabled:
                    var enabled = session.ToggleEnabled();
                    track.Info("切换 LLM 开关草稿: Enabled={Enabled}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        enabled, Context.Guild?.Id, Context.User.Id, session.SessionId);
                    await UpdatePanelAsync(component, session);
                    return;

                case AiConfigEditorSession.ActionResetDefaults:
                    session.ResetEditableToDefaults();
                    track.Info("恢复 LLM 运行参数草稿为默认值: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                        Context.Guild?.Id, Context.User.Id, session.SessionId);
                    await UpdatePanelAsync(component, session);
                    return;

                case AiConfigEditorSession.ActionApply:
                    await ApplyConfigAsync(track, component, session);
                    return;

                default:
                    track.Warning("收到未注册的 LLM 配置面板操作: Action={Action}, UserId={UserId}, SessionId={SessionId}",
                        action, Context.User.Id, sessionId);
                    await RespondAsync(components: MessagePrefab.FunctionFail($"未注册的 Action: {action}"), ephemeral: true);
                    return;
            }
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理 LLM 配置面板交互异常: Action={Action}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                action, Context.Guild?.Id, Context.User.Id, sessionId);
        }
    }

    [ModalInteraction("aicfg:*:*", ignoreGroupNames: true)]
    public async Task HandleConfigModalAsync(string action, string sessionId, AiConfigEditorModal modal)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            if (Context.Interaction is not SocketModal socketModal)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前交互不是模态窗交互"), ephemeral: true);
                return;
            }

            if (!TryGetOwnedSession(track, action, sessionId, out var session, out var sessionError))
            {
                await RespondAsync(components: MessagePrefab.AuthFail(sessionError), ephemeral: true);
                return;
            }

            if (!await EnsureMaintainerAsync(track, $"aicfg-modal:{action}"))
            {
                return;
            }

            if (session.IsFinished)
            {
                await RespondAsync(components: MessagePrefab.AnyNotifier("该 LLM 配置编辑会话已结束", "### 会话已结束"), ephemeral: true);
                return;
            }

            if (!_configStore.CurrentDeployerConfig.AllowModifyByInteraction)
            {
                await RespondAsync(components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改"), ephemeral: true);
                return;
            }

            if (!string.Equals(action, AiConfigEditorSession.ActionEditParams, StringComparison.Ordinal))
            {
                await RespondAsync(components: MessagePrefab.FunctionFail($"未注册的 Modal Action: {action}"), ephemeral: true);
                return;
            }

            if (!TryApplyParametersModal(socketModal.Data, session, out var error))
            {
                track.Warning("LLM 参数模态窗校验失败: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}, Reason={Reason}",
                    Context.Guild?.Id, Context.User.Id, session.SessionId, error);
                await RespondAsync(components: MessagePrefab.AnyFail(error, "### 输入无效"), ephemeral: true);
                return;
            }

            track.Info("已更新 LLM 配置草稿: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                Context.Guild?.Id, Context.User.Id, session.SessionId);

            await socketModal.UpdateAsync(msg =>
            {
                msg.Components = session.Render();
                msg.AllowedMentions = AllowedMentions.None;
            });
        }
        catch (Exception ex)
        {
            track.Error(ex, "处理 LLM 配置模态窗异常: Action={Action}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
                action, Context.Guild?.Id, Context.User.Id, sessionId);
        }
    }

    private async Task ApplyConfigAsync(
        TrackScope track,
        SocketMessageComponent component,
        AiConfigEditorSession session)
    {
        if (!_configStore.CurrentDeployerConfig.AllowModifyByInteraction)
        {
            await RespondAsync(components: MessagePrefab.FunctionFail("当前配置不允许通过交互修改"), ephemeral: true);
            return;
        }

        if (!await EnsureMaintainerAsync(track, "aicfg:apply"))
        {
            return;
        }

        if (!session.TryBeginApply())
        {
            await RespondAsync(components: MessagePrefab.AnyNotifier("该会话正在应用或已结束", "### 会话已锁定"), ephemeral: true);
            return;
        }

        IReadOnlyList<string> errors;
        try
        {
            errors = ApplySessionToConfig(_configStore, session);
        }
        catch
        {
            session.EndApply(succeeded: false);
            throw;
        }

        if (errors.Count > 0)
        {
            session.EndApply(succeeded: false);
            track.Warning("应用 LLM 配置失败: GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}, Errors={Errors}",
                Context.Guild?.Id, Context.User.Id, session.SessionId, string.Join(" | ", errors));

            var reason = errors.Count == 1
                ? errors[0]
                : string.Join('\n', errors.Select((item, index) => $"{index + 1}. {item}"));

            await RespondAsync(components: MessagePrefab.FunctionFail(reason), ephemeral: true);
            return;
        }

        session.EndApply(succeeded: true);
        _sessionManager.TryRemove(session.SessionId);

        var applied = session.BuildConfig();
        track.Info(
            "LLM 配置已应用并热生效: Enabled={Enabled}, BaseUrl={BaseUrl}, Model={Model}, Effort={Effort}, Timeout={Timeout}s, MaxRetries={Retries}, GuildId={GuildId}, UserId={UserId}, SessionId={SessionId}",
            applied.Enabled, applied.BaseUrl, applied.DefaultModel, applied.ReasoningEffort,
            applied.RequestTimeoutSeconds, applied.MaxRetries, Context.Guild?.Id, Context.User.Id, session.SessionId);

        _audit.Info(
            "LLM 运行配置变更已落盘: ActorId={ActorId}, GuildId={GuildId}, Enabled={Enabled}, BaseUrl={BaseUrl}, Model={Model}, Effort={Effort}, Timeout={Timeout}s, MaxRetries={Retries}",
            Context.User.Id, Context.Guild?.Id, applied.Enabled, applied.BaseUrl,
            applied.DefaultModel, applied.ReasoningEffort, applied.RequestTimeoutSeconds, applied.MaxRetries);

        await UpdatePanelAsync(component, session);
    }

    private bool TryGetOwnedSession(
        TrackScope track,
        string action,
        string sessionId,
        out AiConfigEditorSession session,
        out string error)
    {
        session = null!;
        error = string.Empty;

        var parsed = HasPrefixSessionId.TryParse(sessionId);
        if (parsed is null || !ulong.TryParse(parsed.Prefix, out var ownerId))
        {
            track.Error("LLM 配置面板无法解析会话前缀: Action={Action}, SessionId={SessionId}, UserId={UserId}",
                action, sessionId, Context.User.Id);
            error = "未能解析会话前缀";
            return false;
        }

        if (ownerId != Context.User.Id)
        {
            track.Warning("非 LLM 配置面板创建者尝试操作: Action={Action}, SessionId={SessionId}, UserId={UserId}, OwnerId={OwnerId}",
                action, sessionId, Context.User.Id, ownerId);
            error = "非交互创建者不可操作";
            return false;
        }

        if (!_sessionManager.TryGet<AiConfigEditorSession>(sessionId, out var found) || found is null)
        {
            track.Warning("LLM 配置编辑会话不存在或已过期: Action={Action}, SessionId={SessionId}, UserId={UserId}",
                action, sessionId, Context.User.Id);
            error = "交互已过期，请重新执行 /llm配置 编辑";
            return false;
        }

        session = found;
        return true;
    }

    private async Task<bool> EnsureMaintainerAsync(TrackScope track, string action)
    {
        var failure = await ValidateMaintainerAsync(Context, _configStore);
        if (failure is null)
        {
            return true;
        }

        track.Warning("LLM 维护鉴权未通过: Action={Action}, GuildId={GuildId}, UserId={UserId}",
            action, Context.Guild?.Id, Context.User.Id);
        await RespondAsync(components: failure, ephemeral: true);
        return false;
    }

    private static Task UpdatePanelAsync(SocketMessageComponent component, AiConfigEditorSession session) =>
        component.UpdateAsync(msg =>
        {
            msg.Components = session.Render();
            msg.AllowedMentions = AllowedMentions.None;
        });

    /// <summary>校验当前用户是否是部署者或主维护者（严格走 RequireMaintainer，不限频道）。</summary>
    internal static Task<MessageComponent?> ValidateMaintainerAsync(
        IInteractionContext context,
        IAiConfigStore configStore) =>
        RuleEngine.ValidateAsync(
            context,
            new BaseRuleSet.RequireMaintainer(configStore.CurrentDeployerConfig.GetMaintainerIds()));

    /// <summary>将会话草稿中允许编辑的 6 项运行参数写回配置文件，绝不覆写 ApiKeyFile 与 ApiKeyEnvironmentVariable。</summary>
    internal static IReadOnlyList<string> ApplySessionToConfig(
        IAiConfigStore configStore,
        AiConfigEditorSession session)
    {
        var draft = session.BuildConfig();
        return configStore.TryUpdateAiConfig(ai =>
        {
            ai.Enabled = draft.Enabled;
            ai.BaseUrl = draft.BaseUrl;
            ai.DefaultModel = draft.DefaultModel;
            ai.ReasoningEffort = draft.ReasoningEffort;
            ai.RequestTimeoutSeconds = draft.RequestTimeoutSeconds;
            ai.MaxRetries = draft.MaxRetries;
        });
    }

    /// <summary>执行「重载密钥」：读取校验密钥文件，成功后清除运行期内存覆盖使其立即生效；失败时保留原有运行期密钥。</summary>
    internal static KeyFileOperationOutcome ExecuteReloadKey(
        IAiConfigStore configStore,
        IAiKeyConfigurator keyConfigurator,
        IAiKeyProvider keyProvider,
        ILogger? logger = null)
    {
        var aiConfig = configStore.CurrentAiConfig;
        if (string.IsNullOrWhiteSpace(aiConfig.ApiKeyFile))
        {
            return new KeyFileOperationOutcome(
                Success: false,
                Message: "未配置 `AiConfig.ApiKeyFile`，无法从文件重载密钥。",
                KeyLength: null,
                ClearedRuntimeKey: false,
                ActiveSource: keyProvider.GetActiveKeySource());
        }

        if (!SecretFileReader.TryReadFile(aiConfig.ApiKeyFile, out var loadedKey, out var readError, logger, "AiConfig.ApiKeyFile")
            || loadedKey is null)
        {
            return new KeyFileOperationOutcome(
                Success: false,
                Message: $"从密钥文件重载失败：{readError}（原有运行期设置保持不变）。",
                KeyLength: null,
                ClearedRuntimeKey: false,
                ActiveSource: keyProvider.GetActiveKeySource());
        }

        var hadRuntimeKey = keyConfigurator.HasRuntimeKey;
        keyConfigurator.SetApiKey(null);
        var activeSource = keyProvider.GetActiveKeySource();

        var clearedNote = hadRuntimeKey ? "，并已清除运行期内存覆盖" : string.Empty;
        var baseMessage = activeSource == AiKeySource.ExplicitOption
            ? $"已从密钥文件重新读取并验证（{loadedKey.Length} 字符）{clearedNote}；但当前存在最高优先级显式配置，实际仍以显式配置为准。"
            : $"已从密钥文件重新读取并验证（{loadedKey.Length} 字符）{clearedNote}，当前已生效（来源：密钥文件）。";

        if (!aiConfig.Enabled)
        {
            baseMessage += "\n注意：当前配置中 `AiConfig.Enabled = false`，开启后才会实际调用 AI。";
        }

        return new KeyFileOperationOutcome(
            Success: true,
            Message: baseMessage,
            KeyLength: loadedKey.Length,
            ClearedRuntimeKey: hadRuntimeKey,
            ActiveSource: activeSource);
    }

    /// <summary>执行「覆盖密钥」：校验门控与输入后原子写入 <c>AiConfig.ApiKeyFile</c>（0600），成功后清除运行期覆盖使其立即生效。</summary>
    internal static KeyFileOperationOutcome ExecuteOverwriteKey(
        IAiConfigStore configStore,
        IAiKeyConfigurator keyConfigurator,
        IAiKeyProvider keyProvider,
        string? rawKey,
        ILogger? logger = null)
    {
        if (!configStore.CurrentDeployerConfig.AllowModifyByInteraction)
        {
            return new KeyFileOperationOutcome(
                Success: false,
                Message: "当前配置不允许通过交互修改（`DeployerConfig.AllowModifyByInteraction = false`）。",
                KeyLength: null,
                ClearedRuntimeKey: false,
                ActiveSource: keyProvider.GetActiveKeySource());
        }

        var aiConfig = configStore.CurrentAiConfig;
        if (string.IsNullOrWhiteSpace(aiConfig.ApiKeyFile))
        {
            return new KeyFileOperationOutcome(
                Success: false,
                Message: "未配置 `AiConfig.ApiKeyFile`，无法覆写密钥文件。",
                KeyLength: null,
                ClearedRuntimeKey: false,
                ActiveSource: keyProvider.GetActiveKeySource());
        }

        if (!SecretFileReader.TryWriteFile(aiConfig.ApiKeyFile, rawKey, out var writeError, logger, "AiConfig.ApiKeyFile"))
        {
            return new KeyFileOperationOutcome(
                Success: false,
                Message: writeError,
                KeyLength: null,
                ClearedRuntimeKey: false,
                ActiveSource: keyProvider.GetActiveKeySource());
        }

        var keyLength = rawKey!.Trim().Length;
        var hadRuntimeKey = keyConfigurator.HasRuntimeKey;
        keyConfigurator.SetApiKey(null);
        var activeSource = keyProvider.GetActiveKeySource();

        var clearedNote = hadRuntimeKey ? "，并已清除运行期内存覆盖" : string.Empty;
        var baseMessage = activeSource == AiKeySource.ExplicitOption
            ? $"已原子覆写密钥文件（{keyLength} 字符）{clearedNote}；但当前存在最高优先级显式配置，实际仍以显式配置为准。"
            : $"已原子覆写密钥文件（{keyLength} 字符）{clearedNote}，当前已立即生效（来源：密钥文件）。";

        if (!aiConfig.Enabled)
        {
            baseMessage += "\n注意：当前配置中 `AiConfig.Enabled = false`，开启后才会实际调用 AI。";
        }

        return new KeyFileOperationOutcome(
            Success: true,
            Message: baseMessage,
            KeyLength: keyLength,
            ClearedRuntimeKey: hadRuntimeKey,
            ActiveSource: activeSource);
    }

    internal static Modal BuildParametersModal(CustomId customId, AiConfig config)
    {
        var currentEffort = config.ParseReasoningEffort();
        var effortOptions = new List<SelectMenuOptionBuilder>
        {
            new("None（关闭思考）", nameof(AiReasoningEffort.None), isDefault: currentEffort == AiReasoningEffort.None),
            new("Low（轻度思考）", nameof(AiReasoningEffort.Low), isDefault: currentEffort == AiReasoningEffort.Low),
            new("High（深度思考）", nameof(AiReasoningEffort.High), isDefault: currentEffort == AiReasoningEffort.High),
            new("Max（最高思考）", nameof(AiReasoningEffort.Max), isDefault: currentEffort == AiReasoningEffort.Max),
        };

        return new ModalBuilder()
            .WithTitle("编辑 LLM 运行参数")
            .WithCustomId(customId.ToString())
            .AddTextInput(
                label: "API 根地址（BaseUrl）",
                customId: FieldBaseUrl,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 300,
                required: true,
                value: config.BaseUrl,
                description: "必须是有效的 http/https 绝对地址（例如 https://api.deepseek.com）")
            .AddTextInput(
                label: "默认模型名（DefaultModel）",
                customId: FieldDefaultModel,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 100,
                required: true,
                value: config.DefaultModel,
                description: "例如 deepseek-flash / deepseek-chat / deepseek-reasoner")
            .AddSelectMenu(
                label: "思考力度（ReasoningEffort）",
                customId: FieldReasoningEffort,
                options: effortOptions,
                minValues: 1,
                maxValues: 1,
                required: true,
                type: ComponentType.SelectMenu,
                description: "控制推理模型的思考档位")
            .AddTextInput(
                label: "单次请求超时（秒）",
                customId: FieldTimeoutSeconds,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 4,
                required: true,
                value: config.RequestTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
                description: $"{AiConfig.RequestTimeoutMinSeconds}–{AiConfig.RequestTimeoutMaxSeconds}（默认 90）")
            .AddTextInput(
                label: "最大重试次数",
                customId: FieldMaxRetries,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 2,
                required: true,
                value: config.MaxRetries.ToString(CultureInfo.InvariantCulture),
                description: $"{AiConfig.MaxRetriesMin}–{AiConfig.MaxRetriesMax}（默认 2）")
            .Build();
    }

    internal static bool TryApplyParametersModal(
        IModalInteractionData data,
        AiConfigEditorSession session,
        out string error)
    {
        error = string.Empty;

        var rawBaseUrl = data.Components.FirstOrDefault(c => c.CustomId == FieldBaseUrl)?.Value?.Trim();
        if (!Uri.TryCreate(rawBaseUrl, UriKind.Absolute, out var parsedUri)
            || (!string.Equals(parsedUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(parsedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"API 根地址必须是有效的 http/https 绝对地址，当前值为 '{rawBaseUrl}'";
            return false;
        }

        var rawModel = data.Components.FirstOrDefault(c => c.CustomId == FieldDefaultModel)?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(rawModel))
        {
            error = "默认模型名不能为空";
            return false;
        }

        var effortComponent = data.Components.FirstOrDefault(c => c.CustomId == FieldReasoningEffort);
        var rawEffort = effortComponent?.Values?.FirstOrDefault() ?? effortComponent?.Value;
        if (string.IsNullOrWhiteSpace(rawEffort)
            || !Enum.TryParse<AiReasoningEffort>(rawEffort.Trim(), ignoreCase: true, out var parsedEffort))
        {
            error = $"思考力度必须是 None / Low / High / Max 之一，当前值为 '{rawEffort}'";
            return false;
        }

        var rawTimeout = data.Components.FirstOrDefault(c => c.CustomId == FieldTimeoutSeconds)?.Value;
        if (string.IsNullOrWhiteSpace(rawTimeout)
            || !int.TryParse(rawTimeout.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeoutSeconds)
            || timeoutSeconds is < AiConfig.RequestTimeoutMinSeconds or > AiConfig.RequestTimeoutMaxSeconds)
        {
            error = $"单次请求超时必须是 {AiConfig.RequestTimeoutMinSeconds}–{AiConfig.RequestTimeoutMaxSeconds} 之间的整数（秒）";
            return false;
        }

        var rawRetries = data.Components.FirstOrDefault(c => c.CustomId == FieldMaxRetries)?.Value;
        if (string.IsNullOrWhiteSpace(rawRetries)
            || !int.TryParse(rawRetries.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxRetries)
            || maxRetries is < AiConfig.MaxRetriesMin or > AiConfig.MaxRetriesMax)
        {
            error = $"最大重试次数必须是 {AiConfig.MaxRetriesMin}–{AiConfig.MaxRetriesMax} 之间的整数";
            return false;
        }

        session.SetParameters(rawBaseUrl!, rawModel, parsedEffort.ToString(), timeoutSeconds, maxRetries);
        return true;
    }

    internal static string FormatSetKeySuccessMessage(int keyLength, bool aiEnabled)
    {
        var baseLine = $"AI API Key 已设置（{keyLength} 字符），仅当前进程内存有效。";
        return aiEnabled
            ? baseLine
            : $"{baseLine}\n注意：当前配置中 `AiConfig.Enabled = false`，开启后才会实际调用 AI。";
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
                ? $"已清除运行期设置的 AI API Key，当前已回落至{fallbackLabel}中的 Key（AI 仍可用）。"
                : "已清除运行期设置的 AI API Key；当前未检测到可用密钥文件或环境变量，AI 功能将自动降级。";
        }

        return fallbackLabel is not null
            ? $"当前没有运行期设置的 AI API Key（当前使用{fallbackLabel}中的 Key，AI 可用）。"
            : "当前没有运行期设置的 AI API Key，且未检测到可用密钥文件或环境变量（AI 功能将自动降级）。";
    }

    internal static MessageComponent BuildStatusCard(
        AiConfig aiConfig,
        AiKeySource activeSource,
        bool hasReadableFileKey,
        bool hasEnvKey)
    {
        var envVarName = string.IsNullOrWhiteSpace(aiConfig.ApiKeyEnvironmentVariable)
            ? "(未指定)"
            : aiConfig.ApiKeyEnvironmentVariable;
        var hasFilePath = !string.IsNullOrWhiteSpace(aiConfig.ApiKeyFile);

        var keyStatus = activeSource switch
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
            ? "已关闭，AI 调用跳过/降级"
            : isAvailable
                ? "正常启用 AI 推理"
                : "缺少密钥，自动降级";

        var sb = new StringBuilder();
        sb.AppendLine($"- 功能开关: **{(aiConfig.Enabled ? "已启用" : "已关闭")}**");
        sb.AppendLine($"- 模型 / 思考力度: `{aiConfig.DefaultModel}` / `{aiConfig.ReasoningEffort}`");
        sb.AppendLine($"- 接口地址 / 超时: `{aiConfig.BaseUrl}` / `{aiConfig.RequestTimeoutSeconds}s`（重试 {aiConfig.MaxRetries} 次）");
        sb.AppendLine($"- 密钥文件: {(hasFilePath ? (hasReadableFileKey ? "已配置（可读）" : "已配置（不可读或为空）") : "未配置")}");
        sb.AppendLine($"- 当前密钥来源: {keyStatus}");
        sb.Append($"- 运行行为: **{runtimeBehavior}**");

        return aiConfig.Enabled && isAvailable
            ? MessagePrefab.AnySuccess(sb.ToString(), "### 🤖 LLM 运行状态")
            : MessagePrefab.AnyNotifier(sb.ToString(), "### 🤖 LLM 运行状态");
    }

    private static Modal CreateSetKeyModal() =>
        new ModalBuilder()
            .WithTitle("设置运行期 AI API Key")
            .WithCustomId(AiMaintenanceIds.KeySetModalCustomId)
            .AddTextInput(
                label: "API Key",
                customId: AiMaintenanceIds.KeyFieldCustomId,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 512,
                required: true,
                description: "仅保存在进程内存，重启后自动回落到密钥文件或环境变量")
            .Build();

    private static Modal CreateOverwriteKeyModal() =>
        new ModalBuilder()
            .WithTitle("覆盖磁盘 AI 密钥文件")
            .WithCustomId(AiMaintenanceIds.KeyOverwriteModalCustomId)
            .AddTextInput(
                label: "新 API Key",
                customId: AiMaintenanceIds.KeyFieldCustomId,
                style: TextInputStyle.Short,
                minLength: 1,
                maxLength: 512,
                required: true,
                description: "将原子覆写到 AiConfig.ApiKeyFile（0600 权限）并立即生效")
            .Build();
}

internal sealed record KeyFileOperationOutcome(
    bool Success,
    string Message,
    int? KeyLength,
    bool ClearedRuntimeKey,
    AiKeySource ActiveSource);

/// <summary>
/// InteractionService 要求 <c>[ModalInteraction]</c> 最后一个参数实现 <see cref="IModal"/>；
/// 实际值由 <see cref="AiMaintenanceModule"/> 从 <c>modal.Data.Components</c> 解析。
/// </summary>
public sealed class AiKeyInputModal : IModal
{
    public string Title => "设置 AI API Key";
}

/// <summary>LLM 参数编辑模态窗标记类型。</summary>
public sealed class AiConfigEditorModal : IModal
{
    public string Title => "编辑 LLM 运行参数";
}
