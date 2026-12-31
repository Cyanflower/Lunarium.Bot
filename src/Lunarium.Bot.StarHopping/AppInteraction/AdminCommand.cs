using System.Text;

using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.StarHopping.Model;
using Lunarium.Bot.StarHopping.Services;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.StarHopping.AppInteraction;

/// <summary>维护组管理命令：发布入口面板与全局黑名单增删查。</summary>
[Group("管理", "管理命令")]
public sealed class AdminCommand : InteractionModuleBase<SocketInteractionContext>
{
    private const int MaxListEntries = 20;
    private const int MaxListReasonLength = 80;

    private readonly ILogger _logger;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly PanelService _panelService;
    private readonly BlacklistService _blacklistService;
    private readonly StarLightRoleService _roleService;
    private readonly UserOperationGate _userGate;

    public AdminCommand(
        ILogger logger,
        ConfigLoader<StarHoppingConfig> configLoader,
        PanelService panelService,
        BlacklistService blacklistService,
        StarLightRoleService roleService,
        UserOperationGate userGate)
    {
        _logger = logger.ForContext("AppInteraction.AdminCommand");
        _configLoader = configLoader;
        _panelService = panelService;
        _blacklistService = blacklistService;
        _roleService = roleService;
        _userGate = userGate;
    }

    [SlashCommand("发布入口面板", "将星图入口面板发布或更新到本服务器配置的入口面板频道")]
    public async Task PublishEntryPanelAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"), ephemeral: true);
                return;
            }

            if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var config))
            {
                await FollowupAsync(components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"), ephemeral: true);
                return;
            }

            var failure = await ValidateAdminAsync(config);
            if (failure is not null)
            {
                track.Warning("管理命令鉴权失败: Command=发布入口面板, GuildId={GuildId}, UserId={UserId}",
                    guild.Id, Context.User.Id);
                await FollowupAsync(components: failure, ephemeral: true);
                return;
            }

            var result = await _panelService.PublishAsync(guild, Context.User.Id, CancellationToken.None);
            if (!result.Success || result.Message is null)
            {
                track.Warning("发布入口面板失败: GuildId={GuildId}, Error={Error}",
                    guild.Id, result.Error);
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(result.Error ?? "发布入口面板失败", "### 发布失败"),
                    ephemeral: true);
                return;
            }

            var summary = new StringBuilder();
            summary.AppendLine(result.Updated
                ? $"入口面板已原地更新: {result.Message.GetJumpUrl()}"
                : $"入口面板已发布: {result.Message.GetJumpUrl()}");
            if (!string.IsNullOrWhiteSpace(result.Warning))
            {
                summary.AppendLine($"⚠️ {result.Warning}");
            }

            track.Info("入口面板已发布: GuildId={GuildId}, ChannelId={ChannelId}, MessageId={MessageId}, Updated={Updated}, OperatorId={OperatorId}",
                guild.Id, result.Message.Channel.Id, result.Message.Id, result.Updated, Context.User.Id);

            await FollowupAsync(
                components: MessagePrefab.OperateSuccess(summary.ToString()),
                ephemeral: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "执行发布入口面板命令失败: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
            await TryFollowupErrorAsync();
        }
    }

    [SlashCommand("添加黑名单", "将用户加入全局黑名单并移除其已持有的星辉身份组")]
    public async Task AddBlacklistAsync(
        [Summary("用户", "要加入全局黑名单的用户")] IUser user,
        [Summary("原因", "加入黑名单的原因（不超过 500 字）")] string reason,
        [Summary("时长", "可选，例如 30m、12h、7d、1d12h；不填表示永久")] string? duration = null)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"), ephemeral: true);
                return;
            }

            if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var config))
            {
                await FollowupAsync(components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"), ephemeral: true);
                return;
            }

            var failure = await ValidateAdminAsync(config);
            if (failure is not null)
            {
                track.Warning("管理命令鉴权失败: Command=添加黑名单, GuildId={GuildId}, UserId={UserId}",
                    guild.Id, Context.User.Id);
                await FollowupAsync(components: failure, ephemeral: true);
                return;
            }

            var trimmedReason = reason?.Trim() ?? string.Empty;
            if (trimmedReason.Length == 0)
            {
                await FollowupAsync(components: MessagePrefab.AnyFail("原因不能为空", "### 输入无效"), ephemeral: true);
                return;
            }

            if (trimmedReason.Length > BlacklistService.MaxReasonLength)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(
                        $"原因不能超过 {BlacklistService.MaxReasonLength} 字",
                        "### 输入无效"),
                    ephemeral: true);
                return;
            }

            if (!DurationParser.TryParse(duration, out var parsedDuration, out var durationError))
            {
                await FollowupAsync(components: MessagePrefab.AnyFail(durationError, "### 输入无效"), ephemeral: true);
                return;
            }

            // 与领取身份组共用用户级互斥锁：写入黑名单与回收身份组期间阻止同一用户领取。
            using var userGate = await _userGate.AcquireAsync(user.Id, CancellationToken.None);

            var now = DateTimeOffset.UtcNow;
            var expiresAt = parsedDuration is { } validDuration
                ? now + validDuration
                : (DateTimeOffset?)null;

            var entry = await _blacklistService.AddOrUpdateAsync(
                user.Id,
                trimmedReason,
                expiresAt,
                Context.User.Id,
                now);

            var removal = await _roleService.RemoveFromAllConfiguredGuildsAsync(
                user.Id,
                $"全局黑名单移除身份组: {trimmedReason}",
                CancellationToken.None);

            var summary = new StringBuilder();
            summary.AppendLine($"已将 `{user.Id}` 加入全局黑名单");
            summary.AppendLine($"- 原因: {entry.Reason}");
            summary.AppendLine(entry.ExpiresAtUtc is { } expiry
                ? $"- 到期时间: <t:{expiry.ToUnixTimeSeconds()}:F>（<t:{expiry.ToUnixTimeSeconds()}:R>）"
                : "- 到期时间: 永久");
            summary.AppendLine($"- 已从 {removal.Removed} 个服务器移除「星辉」身份组（跳过 {removal.Skipped}，失败 {removal.Failed}）");

            foreach (var error in removal.Errors.Take(5))
            {
                summary.AppendLine($"  - ⚠️ {error}");
            }

            track.Info(
                "全局黑名单新增/更新: TargetUserId={TargetUserId}, ExpiresAt={ExpiresAt}, Removed={Removed}, Failed={Failed}, OperatorId={OperatorId}",
                user.Id, entry.ExpiresAtUtc, removal.Removed, removal.Failed, Context.User.Id);

            await FollowupAsync(
                components: removal.Failed > 0
                    ? MessagePrefab.AnyNotifier(summary.ToString(), "### 已加入黑名单（部分身份组移除失败）")
                    : MessagePrefab.OperateSuccess(summary.ToString()),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "添加黑名单失败: TargetUserId={TargetUserId}, UserId={UserId}",
                user.Id, Context.User.Id);
            await TryFollowupErrorAsync();
        }
    }

    [SlashCommand("移除黑名单", "将用户移出全局黑名单（不会自动恢复身份组）")]
    public async Task RemoveBlacklistAsync(
        [Summary("用户", "要移出全局黑名单的用户")] IUser user)
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"), ephemeral: true);
                return;
            }

            if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var config))
            {
                await FollowupAsync(components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"), ephemeral: true);
                return;
            }

            var failure = await ValidateAdminAsync(config);
            if (failure is not null)
            {
                track.Warning("管理命令鉴权失败: Command=移除黑名单, GuildId={GuildId}, UserId={UserId}",
                    guild.Id, Context.User.Id);
                await FollowupAsync(components: failure, ephemeral: true);
                return;
            }

            using var userGate = await _userGate.AcquireAsync(user.Id, CancellationToken.None);
            var removed = await _blacklistService.RemoveAsync(user.Id);
            if (removed is null)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyNotifier($"用户 `{user.Id}` 当前不在黑名单中。", "### 无需移除"),
                    ephemeral: true);
                return;
            }

            track.Info("全局黑名单移除: TargetUserId={TargetUserId}, OperatorId={OperatorId}",
                user.Id, Context.User.Id);
            await FollowupAsync(
                components: MessagePrefab.OperateSuccess($"已将 `{user.Id}` 移出全局黑名单。\n用户可重新点击入口面板领取「星辉」身份组。"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "移除黑名单失败: TargetUserId={TargetUserId}, UserId={UserId}",
                user.Id, Context.User.Id);
            await TryFollowupErrorAsync();
        }
    }

    [SlashCommand("查看黑名单", "查看当前生效的全局黑名单")]
    public async Task ListBlacklistAsync()
    {
        using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10));
        try
        {
            await DeferAsync(ephemeral: true);

            if (Context.Guild is not SocketGuild guild)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail("解析服务器信息失败"), ephemeral: true);
                return;
            }

            if (!_configLoader.Value.GuildConfigs.TryGetValue(guild.Id, out var config))
            {
                await FollowupAsync(components: MessagePrefab.ConfigFail("当前配置中并无本服务器配置"), ephemeral: true);
                return;
            }

            var failure = await ValidateAdminAsync(config);
            if (failure is not null)
            {
                track.Warning("管理命令鉴权失败: Command=查看黑名单, GuildId={GuildId}, UserId={UserId}",
                    guild.Id, Context.User.Id);
                await FollowupAsync(components: failure, ephemeral: true);
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var entries = _blacklistService.ListActive(now);
            if (entries.Count == 0)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyNotifier("当前没有生效中的黑名单记录。", "### 全局黑名单"),
                    ephemeral: true);
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"当前生效 {entries.Count} 条全局黑名单：");
            foreach (var entry in entries.Take(MaxListEntries))
            {
                var expiry = entry.ExpiresAtUtc is { } expiresAt
                    ? $"<t:{expiresAt.ToUnixTimeSeconds()}:R>"
                    : "永久";
                var reason = entry.Reason.Length > MaxListReasonLength
                    ? entry.Reason[..MaxListReasonLength] + "…"
                    : entry.Reason;
                sb.AppendLine($"- `{entry.UserId}` | 到期: {expiry} | 原因: {reason} | 添加人: `{entry.AddedBy}`");
            }

            if (entries.Count > MaxListEntries)
            {
                sb.AppendLine($"-# 其余 {entries.Count - MaxListEntries} 条已省略");
            }

            await FollowupAsync(
                components: MessagePrefab.AnyNotifier(sb.ToString(), "### 全局黑名单"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            track.Error(ex, "查看黑名单失败: GuildId={GuildId}, UserId={UserId}",
                Context.Guild?.Id, Context.User.Id);
            await TryFollowupErrorAsync();
        }
    }

    private Task<MessageComponent?> ValidateAdminAsync(GuildConfig config)
    {
        var maintainerIds = _configLoader.Value.DeployerConfig.GetMaintainerIds();
        return RuleEngine.ValidateAsync(
            Context,
            new BaseRuleSet.MaintainerBypass(maintainerIds),
            new BaseRuleSet.RequireAdminRole(config.StaffRoleIds.ToHashSet()));
    }

    private async Task TryFollowupErrorAsync()
    {
        try
        {
            await FollowupAsync(
                components: MessagePrefab.FunctionFail("执行命令时发生内部错误，请稍后重试"),
                ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "发送管理命令错误提示失败: UserId={UserId}", Context.User.Id);
        }
    }
}
