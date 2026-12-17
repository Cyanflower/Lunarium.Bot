using Discord;
using Lunarium.Bot.Framework.Interaction;

namespace Lunarium.Bot.AI.Interaction;

/// <summary>
/// <c>/llm配置 编辑</c> 交互会话上下文。
/// </summary>
public sealed record AiConfigEditorContext(
    AiConfig Config,
    AiKeySource ActiveKeySource,
    bool AllowModify) : ISessionContext<AiConfigEditorSession>
{
    public AiConfigEditorSession CreateSession(string cacheId, DateTimeOffset expiresAt) =>
        new(cacheId, expiresAt, this);
}

/// <summary>
/// 通用 LLM 运行配置（<see cref="AiConfig"/>）交互式编辑会话。
/// <para>
/// 仅编辑 6 项运行时可热更新字段（<c>Enabled</c> / <c>BaseUrl</c> / <c>DefaultModel</c> / <c>ReasoningEffort</c> /
/// <c>RequestTimeoutSeconds</c> / <c>MaxRetries</c>），绝不修改或向公开频道泄露 <c>ApiKeyFile</c> 磁盘绝对路径与环境变量名。
/// </para>
/// </summary>
public sealed class AiConfigEditorSession : BaseInteractionsSession<AiConfigEditorContext>
{
    public const string ActionEditParams = "editParams";
    public const string ActionToggleEnabled = "toggleEnabled";
    public const string ActionResetDefaults = "resetDefaults";
    public const string ActionApply = "apply";
    public const string ActionCancel = "cancel";

    private readonly object _sync = new();
    private readonly AiConfig _draft;
    private bool _isApplying;
    private bool _isCancel;
    private bool _isComplete;

    protected override string Scope => AiMaintenanceIds.ConfigEditorScope;

    public AiConfigEditorSession(
        string sessionId,
        DateTimeOffset expiresAt,
        AiConfigEditorContext context)
        : base(sessionId, expiresAt, context)
    {
        _draft = context.Config.GetDeepCopy();
    }

    public AiConfig Snapshot
    {
        get
        {
            lock (_sync)
            {
                return _draft.GetDeepCopy();
            }
        }
    }

    public bool IsCancelled
    {
        get
        {
            lock (_sync)
            {
                return _isCancel;
            }
        }
    }

    public bool IsCompleted
    {
        get
        {
            lock (_sync)
            {
                return _isComplete;
            }
        }
    }

    public bool IsFinished
    {
        get
        {
            lock (_sync)
            {
                return _isCancel || _isComplete;
            }
        }
    }

    /// <summary>不注册会话，直接渲染当前 <see cref="AiConfig"/> 的只读预览卡片。</summary>
    public static MessageComponent RenderReadOnlyPreview(AiConfig config, AiKeySource activeKeySource)
    {
        ArgumentNullException.ThrowIfNull(config);

        var context = new AiConfigEditorContext(config, activeKeySource, AllowModify: false);
        return RenderCore(context, config.GetDeepCopy(), customIdFactory: null, isCancel: false, isComplete: false);
    }

    public override MessageComponent Render()
    {
        lock (_sync)
        {
            return RenderCore(Context, _draft.GetDeepCopy(), CustomId, _isCancel, _isComplete);
        }
    }

    public AiConfig BuildConfig() => Snapshot;

    public bool ToggleEnabled()
    {
        lock (_sync)
        {
            _draft.Enabled = !_draft.Enabled;
            return _draft.Enabled;
        }
    }

    public void SetParameters(
        string baseUrl,
        string defaultModel,
        string reasoningEffort,
        int requestTimeoutSeconds,
        int maxRetries)
    {
        lock (_sync)
        {
            _draft.BaseUrl = baseUrl;
            _draft.DefaultModel = defaultModel;
            _draft.ReasoningEffort = reasoningEffort;
            _draft.RequestTimeoutSeconds = requestTimeoutSeconds;
            _draft.MaxRetries = maxRetries;
        }
    }

    /// <summary>仅恢复 6 项可编辑运行参数为默认值，保留 <see cref="AiConfig.ApiKeyFile"/> 与 <see cref="AiConfig.ApiKeyEnvironmentVariable"/>。</summary>
    public void ResetEditableToDefaults()
    {
        var defaults = new AiConfig();
        lock (_sync)
        {
            _draft.Enabled = defaults.Enabled;
            _draft.BaseUrl = defaults.BaseUrl;
            _draft.DefaultModel = defaults.DefaultModel;
            _draft.ReasoningEffort = defaults.ReasoningEffort;
            _draft.RequestTimeoutSeconds = defaults.RequestTimeoutSeconds;
            _draft.MaxRetries = defaults.MaxRetries;
        }
    }

    public bool TryBeginApply()
    {
        lock (_sync)
        {
            if (_isApplying || _isCancel || _isComplete)
            {
                return false;
            }

            _isApplying = true;
            return true;
        }
    }

    public void EndApply(bool succeeded)
    {
        lock (_sync)
        {
            _isApplying = false;
            if (succeeded)
            {
                _isComplete = true;
            }
        }
    }

    public bool TryCancel()
    {
        lock (_sync)
        {
            if (_isApplying || _isCancel || _isComplete)
            {
                return false;
            }

            _isCancel = true;
            return true;
        }
    }

    private static MessageComponent RenderCore(
        AiConfigEditorContext context,
        AiConfig config,
        Func<string, string>? customIdFactory,
        bool isCancel,
        bool isComplete)
    {
        var interactive = context.AllowModify && customIdFactory is not null;
        var disabled = !interactive || isCancel || isComplete;

        var accentColor = isComplete
            ? Color.DarkGreen
            : isCancel
                ? Color.LightGrey
                : !context.AllowModify
                    ? Color.Gold
                    : Color.Blue;

        var title = context.AllowModify
            ? "## 🤖 LLM 运行配置编辑"
            : "## 🤖 LLM 运行配置预览（只读）";

        var keySourceLabel = FormatKeySourceShort(context.ActiveKeySource);
        var keyFileStatus = string.IsNullOrWhiteSpace(config.ApiKeyFile) ? "未配置" : "已配置";

        var builder = new ComponentBuilderV2().WithContainer(container =>
        {
            container.WithAccentColor(accentColor);
            container.WithTextDisplay(title);
            container.WithSeparator();
            container.WithTextDisplay($"""
                ### 运行参数
                - 总开关: **{(config.Enabled ? "已启用" : "已关闭")}**
                - API 地址: `{config.BaseUrl}`
                - 默认模型: `{config.DefaultModel}`
                - 思考力度: `{config.ReasoningEffort}`
                - 单次超时 / 最大重试: **{config.RequestTimeoutSeconds} 秒** / **{config.MaxRetries} 次**
                """);

            if (interactive)
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "编辑参数",
                        customId: customIdFactory!(ActionEditParams),
                        style: ButtonStyle.Primary,
                        emote: new Emoji("⚙️"),
                        disabled: disabled);
                    row.WithButton(
                        label: config.Enabled ? "AI 开关：开" : "AI 开关：关",
                        customId: customIdFactory!(ActionToggleEnabled),
                        style: config.Enabled ? ButtonStyle.Success : ButtonStyle.Secondary,
                        disabled: disabled);
                    row.WithButton(
                        label: "恢复默认",
                        customId: customIdFactory!(ActionResetDefaults),
                        style: ButtonStyle.Secondary,
                        emote: new Emoji("↩️"),
                        disabled: disabled);
                });
            }

            container.WithSeparator();
            // 公开面板故意不展示 ApiKeyFile 绝对路径与密钥明文，仅展示状态。
            container.WithTextDisplay($"""
                ### 密钥状态（只读）
                - 当前生效来源: **{keySourceLabel}**
                - 密钥文件配置: {keyFileStatus}（文件路径与环境变量名仅支持手工编辑 `appsettings.json`）
                - 密钥操作请使用 `/llm配置 状态`、`设置密钥`、`清除密钥`、`重载密钥` 或 `覆盖密钥`
                """);

            container.WithSeparator();
            if (!context.AllowModify)
            {
                container.WithTextDisplay("-# 只读预览模式：当前未开启交互修改（`DeployerConfig.AllowModifyByInteraction = false`），请手工编辑 `appsettings.json`。");
            }
            else if (isCancel)
            {
                container.WithTextDisplay("-# LLM 配置编辑已取消（未写入磁盘）。");
            }
            else if (isComplete)
            {
                container.WithTextDisplay("-# LLM 配置已应用并即时热生效。");
            }
            else
            {
                container.WithActionRow(row =>
                {
                    row.WithButton(
                        label: "应用",
                        customId: customIdFactory!(ActionApply),
                        style: ButtonStyle.Success,
                        emote: new Emoji("✅"),
                        disabled: disabled);
                    row.WithButton(
                        label: "取消",
                        customId: customIdFactory!(ActionCancel),
                        style: ButtonStyle.Danger,
                        emote: new Emoji("✖️"),
                        disabled: disabled);
                });
            }
        });

        // 交互态总组件数 14（Discord Component V2 上限 40）。
        return builder.Build();
    }

    internal static string FormatKeySourceShort(AiKeySource source) => source switch
    {
        AiKeySource.ExplicitOption => "显式配置",
        AiKeySource.Runtime => "运行期内存覆盖",
        AiKeySource.SecretFile => "密钥文件",
        AiKeySource.EnvironmentVariable => "环境变量",
        _ => "未配置",
    };
}
