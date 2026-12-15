using System.Net;
using System.Text;

using Discord;
using Discord.Interactions;
using Discord.WebSocket;

using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Archive.Notifier;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Common.UID;
using Lunarium.Logging;

namespace Lunarium.Bot.Archive.AppInteractionService;

/// <summary>
/// 临时 / 永久锁帖管理命令：锁定 / 解锁 / 列表。
/// <para>
/// 锁定会先归档并锁定帖子，再写入本地定时解锁记录；到期后由归档巡检自动解锁并保持归档。
/// </para>
/// </summary>
[Group("锁帖", "管理本服务器的临时/永久锁帖")]
public sealed class ThreadLockCommands : InteractionModuleBase<SocketInteractionContext>
{
    private const int MaxReasonLength = 200;

    private readonly ILogger _logger;
    private readonly ConfigLoader<ArchiveConfig> _configLoader;
    private readonly ThreadLockService _threadLock;
    private readonly ArchiveOperationService _operationService;

    public ThreadLockCommands(
        ILogger logger,
        ConfigLoader<ArchiveConfig> configLoader,
        ThreadLockService threadLock,
        ArchiveOperationService operationService)
    {
        _logger = logger.ForContext("AppInteraction.ThreadLock");
        _configLoader = configLoader;
        _threadLock = threadLock;
        _operationService = operationService;
    }

    [SlashCommand("锁定", "归档并锁定帖子（可选自动解锁时间）")]
    public async Task LockAsync(
        [Summary("帖子", "帖子 ID、频道提及或 Discord 链接")] string thread,
        [Summary("原因", "锁帖原因（不超过 200 字）")] string reason,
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

            var guildConfig = await ValidateAsync(guild);
            if (guildConfig is null)
            {
                return;
            }

            if (!PriorityArchiveInputParser.TryParseThreadTarget(thread, out var threadId, out var urlGuildId, out var targetError))
            {
                await FollowupAsync(components: MessagePrefab.AnyFail(targetError, "### 输入无效"), ephemeral: true);
                return;
            }

            if (urlGuildId is { } linkedGuildId && linkedGuildId != guild.Id)
            {
                await FollowupAsync(components: MessagePrefab.AuthFail("链接指向其他服务器，不能跨服锁帖"), ephemeral: true);
                return;
            }

            var trimmedReason = reason?.Trim() ?? string.Empty;
            if (trimmedReason.Length == 0)
            {
                await FollowupAsync(components: MessagePrefab.AnyFail("原因不能为空", "### 输入无效"), ephemeral: true);
                return;
            }

            if (trimmedReason.Length > MaxReasonLength)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyFail($"原因不能超过 {MaxReasonLength} 字", "### 输入无效"),
                    ephemeral: true);
                return;
            }

            if (!PriorityArchiveInputParser.TryParseDuration(duration, out var parsedDuration, out var durationError))
            {
                await FollowupAsync(components: MessagePrefab.AnyFail(durationError, "### 输入无效"), ephemeral: true);
                return;
            }

            var expireAt = parsedDuration is { } validDuration
                ? DateTimeOffset.UtcNow + validDuration
                : (DateTimeOffset?)null;

            var result = await _operationService.LockThreadAsync(
                guild.Id,
                threadId,
                Context.User.Id,
                trimmedReason,
                expireAt,
                onlyExtendExpiration: false,
                CancellationToken.None);

            if (result.StatusCode != HttpStatusCode.OK || result.EffectiveEntry is not { } entry)
            {
                await ReplyOperationFailureAsync(result.Message, result.ErrorKind, "锁定帖子");
                return;
            }

            var summary = new StringBuilder();
            summary.AppendLine(result.IsUpdated ? "已更新锁帖" : "已锁定帖子");
            summary.AppendLine($"- 帖子: <#{entry.ThreadId}>");
            summary.AppendLine($"- 作者: {(entry.AuthorId == 0 ? "未知" : $"<@{entry.AuthorId}>")}");
            summary.AppendLine("- 帖子已归档并锁定");
            summary.AppendLine($"- 原因: {trimmedReason}");
            summary.AppendLine($"- 自动解锁: {(entry.ExpireAt is { } expireAtValue ? $"<t:{expireAtValue.ToUnixTimeSeconds()}:F>" : "永久")}");

            if (guildConfig.StaffChannelId == 0 || !result.AuditCardSent)
            {
                summary.AppendLine("⚠️ 未配置管理频道（或发送失败），未发送审计卡片");
            }

            track.Info("{Command} 帖子已锁定: GuildId={GuildId}, ThreadId={ThreadId}, UserId={UserId}, Updated={Updated}, ExpireAt={ExpireAt}",
                "锁定", guild.Id, entry.ThreadId, Context.User.Id, result.IsUpdated, entry.ExpireAt);

            await FollowupAsync(
                components: MessagePrefab.OperateSuccess(summary.ToString()),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 锁定帖子失败: GuildId={GuildId}, UserId={UserId}",
                "锁定", Context.Guild?.Id, Context.User.Id);
            await ReplyErrorAsync("锁定帖子时发生内部错误");
        }
    }

    [SlashCommand("解锁", "解除帖子锁定（默认保持归档）")]
    public async Task UnlockAsync(
        [Summary("帖子", "帖子 ID、频道提及或 Discord 链接")] string thread,
        [Summary("保持归档", "解锁后是否保持归档状态（默认是）")] bool keepArchived = true)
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

            var guildConfig = await ValidateAsync(guild);
            if (guildConfig is null)
            {
                return;
            }

            if (!PriorityArchiveInputParser.TryParseThreadTarget(thread, out var threadId, out var urlGuildId, out var targetError))
            {
                await FollowupAsync(components: MessagePrefab.AnyFail(targetError, "### 输入无效"), ephemeral: true);
                return;
            }

            if (urlGuildId is { } linkedGuildId && linkedGuildId != guild.Id)
            {
                await FollowupAsync(components: MessagePrefab.AuthFail("链接指向其他服务器，不能跨服解锁"), ephemeral: true);
                return;
            }

            var result = await _operationService.UnlockThreadAsync(
                guild.Id,
                threadId,
                Context.User.Id,
                keepArchived,
                CancellationToken.None);

            if (result.StatusCode != HttpStatusCode.OK)
            {
                if (result.CleanedLocalRecord)
                {
                    await FollowupAsync(
                        components: MessagePrefab.AnyNotifier(
                            result.Message ?? "找不到该帖子，已清理本地锁帖记录",
                            "### 未找到"),
                        ephemeral: true);
                    return;
                }

                await ReplyOperationFailureAsync(result.Message, result.ErrorKind, "解锁帖子");
                return;
            }

            var summary = new StringBuilder();
            summary.AppendLine("已解除锁帖");
            summary.AppendLine($"- 帖子: <#{threadId}>");
            summary.AppendLine($"- Discord 状态: {(result.WasLocked ? "原处于锁定状态，已解除锁定" : "原本未处于锁定状态")}");
            summary.AppendLine($"- 归档状态: {(result.WasLocked ? (keepArchived ? "保持归档" : "不保持归档") : "未改动")}");
            summary.AppendLine(result.RemovedLocalEntry is not null
                ? "- 本地锁帖记录: 已清理"
                : "- 本地锁帖记录: 无");

            var auditExpected = result.WasLocked || result.RemovedLocalEntry is not null;
            if (auditExpected && (guildConfig.StaffChannelId == 0 || !result.AuditCardSent))
            {
                summary.AppendLine("⚠️ 未配置管理频道（或发送失败），未发送审计卡片");
            }

            track.Info("{Command} 帖子已解锁: GuildId={GuildId}, ThreadId={ThreadId}, UserId={UserId}, WasLocked={WasLocked}, KeepArchived={KeepArchived}",
                "解锁", guild.Id, threadId, Context.User.Id, result.WasLocked, keepArchived);

            await FollowupAsync(
                components: MessagePrefab.OperateSuccess(summary.ToString()),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 解锁帖子失败: GuildId={GuildId}, UserId={UserId}",
                "解锁", Context.Guild?.Id, Context.User.Id);
            await ReplyErrorAsync("解锁帖子时发生内部错误");
        }
    }

    [SlashCommand("列表", "查看本服务器的锁帖记录")]
    public async Task ListAsync(
        [Summary("作者", "仅显示该作者的锁帖（可选）")] IUser? author = null)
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

            var guildConfig = await ValidateAsync(guild);
            if (guildConfig is null)
            {
                return;
            }

            var entries = _threadLock.ListActive(guild.Id, author?.Id);
            track.Info("{Command} 查询锁帖列表: GuildId={GuildId}, UserId={UserId}, Count={Count}, AuthorId={AuthorId}",
                "列表", guild.Id, Context.User.Id, entries.Count, author?.Id);

            await FollowupAsync(
                components: NotifierComponent.ThreadLockList(guild.Name, entries, DateTimeOffset.UtcNow, author?.Id),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            track.Error(ex, "{Command} 查询锁帖列表失败: GuildId={GuildId}, UserId={UserId}",
                "列表", Context.Guild?.Id, Context.User.Id);
            await ReplyErrorAsync("查询锁帖列表时发生内部错误");
        }
    }

    /// <summary>
    /// 统一的鉴权顺序：服务器 → 已部署配置 → 频道收窄（必须在 MaintainerBypass 之前）→ 维护者绕过 → 管理身份组。
    /// </summary>
    private async Task<GuildConfig?> ValidateAsync(SocketGuild guild)
    {
        if (!_configLoader.Value.DeployGuildConfig.TryGetValue(guild.Id, out var guildConfig))
        {
            await FollowupAsync(components: MessagePrefab.ConfigFail("当前服务器尚未配置归档"), ephemeral: true);
            return null;
        }

        var failure = await RuleEngine.ValidateAsync(
            Context,
            [
                .. StaffChannelGuard.RulesFor(_configLoader, guild.Id),
                new BaseRuleSet.MaintainerBypass(BuildBypassSet()),
                new BaseRuleSet.RequireRole(guildConfig.StaffRoleIds.ToHashSet())
            ]);

        if (failure is not null)
        {
            await FollowupAsync(components: failure, ephemeral: true);
            return null;
        }

        return guildConfig;
    }

    private async Task ReplyOperationFailureAsync(
        string? message,
        ArchiveOperationErrorKind errorKind,
        string action)
    {
        var reason = string.IsNullOrWhiteSpace(message) ? $"{action}失败" : message;

        var component = errorKind switch
        {
            ArchiveOperationErrorKind.InvalidInput => MessagePrefab.AnyFail(reason, "### 输入无效"),
            ArchiveOperationErrorKind.NotFound => MessagePrefab.AnyFail(reason, "### 未找到"),
            ArchiveOperationErrorKind.GuildMismatch => MessagePrefab.AuthFail(reason),
            ArchiveOperationErrorKind.Forbidden => MessagePrefab.AnyFail(reason, "### 鉴权失败"),
            ArchiveOperationErrorKind.PinnedProtected => MessagePrefab.AnyNotifier(reason, "### 置顶保护生效"),
            ArchiveOperationErrorKind.PendingAlertConflict => MessagePrefab.AnyNotifier(reason, "### 置顶监控生效"),
            _ => MessagePrefab.FunctionFail(reason),
        };

        await FollowupAsync(components: component, ephemeral: true);
    }

    private HashSet<ulong> BuildBypassSet()
        => _configLoader.Value.DeployerConfig.DeployerIds
            .Append(_configLoader.Value.DeployerConfig.MaintainerId)
            .ToHashSet();

    private async Task ReplyErrorAsync(string message)
    {
        try
        {
            if (Context.Interaction.HasResponded)
            {
                await FollowupAsync(components: MessagePrefab.FunctionFail(message), ephemeral: true);
            }
            else
            {
                await RespondAsync(components: MessagePrefab.FunctionFail(message), ephemeral: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "回报锁帖命令错误时再次失败");
        }
    }
}
