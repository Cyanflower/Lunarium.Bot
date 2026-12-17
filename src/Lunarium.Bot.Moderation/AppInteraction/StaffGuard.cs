using Discord;
using Discord.Interactions;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Moderation.Model;

namespace Lunarium.Bot.Moderation.AppInteraction;

/// <summary>
/// 统一的 <see cref="RuleEngine"/> 鉴权规则构造：
/// 范围规则（服务器 / 频道收窄）永远排在 <see cref="BaseRuleSet.MaintainerBypass"/> 之前，
/// 防止部署者绕过频道范围约束（遵循 project_style.md §4.2）。
/// </summary>
internal static class StaffGuard
{
    /// <summary>校验斜杠命令权限（校验 StaffCommandChannelId 收窄 + MaintainerBypass + StaffRoleIds）。</summary>
    public static async Task<(GuildConfig? Config, MessageComponent? Failure)> ValidateSlashCommandAsync(
        SocketInteractionContext context,
        ConfigLoader<ModerationConfig> configLoader)
    {
        if (context.Guild is null)
        {
            return (null, MessagePrefab.AuthFail("该命令仅限服务器内使用"));
        }

        if (!configLoader.Value.GuildConfigs.TryGetValue(context.Guild.Id, out var guildConfig))
        {
            return (null, MessagePrefab.ConfigFail("当前服务器尚未配置风控服务"));
        }

        var rules = new List<IAuthRule>();
        if (guildConfig.StaffCommandChannelId != 0)
        {
            rules.Add(new BaseRuleSet.RequireInChannel(new HashSet<ulong> { guildConfig.StaffCommandChannelId }));
        }

        rules.Add(new BaseRuleSet.MaintainerBypass(BuildBypassSet(configLoader)));
        rules.Add(new BaseRuleSet.RequireRole(guildConfig.StaffRoleIds.ToHashSet()));

        var failure = await RuleEngine.ValidateAsync(context, [.. rules]);
        return failure is null ? (guildConfig, null) : (null, failure);
    }

    /// <summary>
    /// 组件/模态回调二次鉴权：必须在对应服务器、位于审单或日志频道内（范围规则优先）、
    /// 且满足 MaintainerBypass 或 StaffRoleIds。
    /// </summary>
    public static async Task<(GuildConfig? Config, MessageComponent? Failure)> ValidateReviewComponentAsync(
        SocketInteractionContext context,
        ConfigLoader<ModerationConfig> configLoader,
        ulong expectedGuildId)
    {
        if (context.Guild is null || context.Guild.Id != expectedGuildId)
        {
            return (null, MessagePrefab.AuthFail("单据不属于当前服务器"));
        }

        if (!configLoader.Value.GuildConfigs.TryGetValue(expectedGuildId, out var guildConfig))
        {
            return (null, MessagePrefab.ConfigFail("当前配置中已没有该服务器"));
        }

        var allowedChannels = new HashSet<ulong>();
        if (guildConfig.ReviewChannelId != 0)
        {
            allowedChannels.Add(guildConfig.ReviewChannelId);
        }

        if (guildConfig.AuditLogChannelId != 0)
        {
            allowedChannels.Add(guildConfig.AuditLogChannelId);
        }

        var rules = new List<IAuthRule>();
        if (allowedChannels.Count > 0)
        {
            rules.Add(new BaseRuleSet.RequireInChannel(allowedChannels));
        }

        rules.Add(new BaseRuleSet.MaintainerBypass(BuildBypassSet(configLoader)));
        rules.Add(new BaseRuleSet.RequireRole(guildConfig.StaffRoleIds.ToHashSet()));

        var failure = await RuleEngine.ValidateAsync(context, [.. rules]);
        return failure is null ? (guildConfig, null) : (null, failure);
    }

    /// <summary>校验当前用户是否是部署者或维护者（仅走 RequireMaintainer，不受频道范围收窄限制）。</summary>
    public static Task<MessageComponent?> ValidateMaintainerAsync(
        IInteractionContext context,
        ConfigLoader<ModerationConfig> configLoader) =>
        RuleEngine.ValidateAsync(
            context,
            new BaseRuleSet.RequireMaintainer(BuildBypassSet(configLoader)));

    /// <summary>
    /// 校验 <c>/维护 编辑配置</c> 入口及组件/模态二次鉴权：
    /// <list type="bullet">
    /// <item>已有配置（修改模式）：前置 <c>StaffCommandChannelId</c> 频道收窄（非 0 时）→ <c>MaintainerBypass</c> → <c>RequireRole(StaffRoleIds)</c>。</item>
    /// <item>无配置（新建模式）：严格走 <c>RequireMaintainer</c>（不限频道）。</item>
    /// </list>
    /// </summary>
    public static async Task<MessageComponent?> ValidateConfigEditorAsync(
        IInteractionContext context,
        ConfigLoader<ModerationConfig> configLoader,
        ulong? expectedGuildId = null)
    {
        if (context.Guild is null)
        {
            return MessagePrefab.AuthFail("该命令仅限服务器内使用");
        }

        if (expectedGuildId.HasValue && context.Guild.Id != expectedGuildId.Value)
        {
            return MessagePrefab.AuthFail("配置会话不属于当前服务器");
        }

        var guildId = context.Guild.Id;
        if (configLoader.Value.GuildConfigs.TryGetValue(guildId, out var guildConfig))
        {
            var rules = new List<IAuthRule>();
            if (guildConfig.StaffCommandChannelId != 0)
            {
                rules.Add(new BaseRuleSet.RequireInChannel(new HashSet<ulong> { guildConfig.StaffCommandChannelId }));
            }

            rules.Add(new BaseRuleSet.MaintainerBypass(BuildBypassSet(configLoader)));
            rules.Add(new BaseRuleSet.RequireRole(guildConfig.StaffRoleIds.ToHashSet()));

            return await RuleEngine.ValidateAsync(context, [.. rules]);
        }

        return await RuleEngine.ValidateAsync(
            context,
            new BaseRuleSet.RequireMaintainer(BuildBypassSet(configLoader)));
    }

    private static HashSet<ulong> BuildBypassSet(ConfigLoader<ModerationConfig> configLoader) =>
        configLoader.Value.DeployerConfig.GetMaintainerIds();
}
