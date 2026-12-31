using System.Net;

using Discord;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;

using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Bot.StarHopping.Model;
using Lunarium.Logging;

using Polly.Retry;

namespace Lunarium.Bot.StarHopping.Services;

public enum RoleGrantStatus
{
    Success,
    AlreadyHasRole,
    RoleNotFound,
    Forbidden,
    Failed,
}

public sealed record RoleGrantResult(RoleGrantStatus Status, string? Error = null);

public sealed record RoleRemovalSummary(
    int Removed,
    int Skipped,
    int Failed,
    IReadOnlyList<string> Errors);

public sealed record DmRoleClaimResult(
    int MemberGuildCount,
    int Granted,
    int AlreadyHasRole,
    int Failed,
    IReadOnlyList<string> Errors);

/// <summary>
/// 「星辉」身份组的发放与回收。所有 Discord REST 调用统一走 <see cref="RateLimitedExecutor"/> + 重试策略。
/// </summary>
public sealed class StarLightRoleService
{
    private const string GrantAuditReason = "通过星图入口面板领取「星辉」身份组";

    private readonly ILogger _logger;
    private readonly ConfigLoader<StarHoppingConfig> _configLoader;
    private readonly DiscordSocketClient _client;
    private readonly RateLimitedExecutor _rateLimiter;
    private readonly AsyncRetryPolicy _httpRetryPolicy;

    public StarLightRoleService(
        ILogger logger,
        ConfigLoader<StarHoppingConfig> configLoader,
        DiscordSocketClient client,
        RateLimitedExecutor rateLimiter)
    {
        _logger = logger.ForContext("Services.StarLightRoleService");
        _configLoader = configLoader;
        _client = client;
        _rateLimiter = rateLimiter;
        _httpRetryPolicy = DiscordRetryPolicy.HttpRetryPolicyConfig(logger);
    }

    public async Task<RoleGrantResult> GrantAsync(
        SocketGuild guild,
        IGuildUser user,
        ulong roleId,
        CancellationToken cancellationToken = default)
    {
        var role = guild.GetRole(roleId);
        if (role is null)
        {
            _logger.Warning("配置的星辉身份组不存在: GuildId={GuildId}, RoleId={RoleId}", guild.Id, roleId);
            return new RoleGrantResult(RoleGrantStatus.RoleNotFound, "配置的「星辉」身份组不存在，请联系管理员检查配置");
        }

        if (user.RoleIds.Contains(roleId))
        {
            return new RoleGrantResult(RoleGrantStatus.AlreadyHasRole);
        }

        try
        {
            await AddRoleAsync(user, role, cancellationToken);

            _logger.Info("已发放星辉身份组: GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                guild.Id, user.Id, roleId);
            return new RoleGrantResult(RoleGrantStatus.Success);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.Warning(ex, "发放星辉身份组被拒绝(403): GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                guild.Id, user.Id, roleId);
            return new RoleGrantResult(RoleGrantStatus.Forbidden, "Bot 缺少管理身份组权限或身份组层级不足，请联系管理员");
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            _logger.Warning(ex, "发放星辉身份组失败(404): GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                guild.Id, user.Id, roleId);
            return new RoleGrantResult(RoleGrantStatus.RoleNotFound, "配置的「星辉」身份组不存在，请联系管理员检查配置");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "发放星辉身份组失败: GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                guild.Id, user.Id, roleId);
            return new RoleGrantResult(RoleGrantStatus.Failed, "发放身份组失败，请稍后重试");
        }
    }

    /// <summary>
    /// 从所有已配置服务器移除用户的「星辉」身份组。单个服务器失败不中断其余服务器。
    /// </summary>
    public async Task<RoleRemovalSummary> RemoveFromAllConfiguredGuildsAsync(
        ulong userId,
        string auditReason,
        CancellationToken cancellationToken = default)
    {
        var removed = 0;
        var skipped = 0;
        var failed = 0;
        var errors = new List<string>();
        var safeAuditReason = auditReason.Length > 400 ? auditReason[..400] : auditReason;

        foreach (var (guildId, guildConfig) in _configLoader.Value.GuildConfigs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (guildConfig.StarLightRoleId == 0)
            {
                continue;
            }

            var guild = _client.GetGuild(guildId);
            if (guild is null)
            {
                skipped++;
                continue;
            }

            var role = guild.GetRole(guildConfig.StarLightRoleId);
            if (role is null)
            {
                skipped++;
                continue;
            }

            try
            {
                // 不信任本地成员缓存中的 RoleIds：未启用 GuildMembers intent 或由 REST 修改角色后缓存可能过期，
                // 直接查 REST 获取最新成员角色，避免误判“未持有角色”而跳过回收。
                var guildUser = await FetchGuildUserAsync(guildId, userId, cancellationToken);

                if (!guildUser.RoleIds.Contains(role.Id))
                {
                    skipped++;
                    continue;
                }

                await _httpRetryPolicy.ExecuteAsync(
                    token => _rateLimiter.WriteAndWaitAsync(
                        async _ => await guildUser.RemoveRoleAsync(role, new RequestOptions { AuditLogReason = safeAuditReason }),
                        token),
                    cancellationToken);

                removed++;
                _logger.Info("已从服务器移除星辉身份组: GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                    guildId, userId, role.Id);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
            {
                skipped++;
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
            {
                failed++;
                var message = $"服务器 {guildId}: 缺少管理身份组权限或身份组层级不足";
                errors.Add(message);
                _logger.Warning(ex, "移除星辉身份组被拒绝(403): GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                    guildId, userId, role.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"服务器 {guildId}: {ex.Message}");
                _logger.Error(ex, "移除星辉身份组失败: GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                    guildId, userId, role.Id);
            }
        }

        return new RoleRemovalSummary(removed, skipped, failed, errors);
    }

    /// <summary>返回用户属于成员且 Bot 当前连接的已配置服务器 ID 列表（通过 REST 实时核验）。</summary>
    public async Task<IReadOnlyList<ulong>> GetMemberGuildIdsAsync(
        ulong userId,
        CancellationToken cancellationToken = default)
    {
        var memberGuildIds = new List<ulong>();

        foreach (var guildId in _configLoader.Value.GuildConfigs.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_client.GetGuild(guildId) is null)
            {
                continue;
            }

            try
            {
                await FetchGuildUserAsync(guildId, userId, cancellationToken);
                memberGuildIds.Add(guildId);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
            {
                // 不是该服务器成员
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
            {
                _logger.Warning(ex, "查询成员资格被拒绝(403): GuildId={GuildId}, UserId={UserId}", guildId, userId);
            }
        }

        return memberGuildIds;
    }

    /// <summary>
    /// 在用户所属的所有已配置服务器中发放「星辉」身份组；单个服务器失败不中断其余服务器。
    /// </summary>
    public async Task<DmRoleClaimResult> GrantInAllMemberGuildsAsync(
        ulong userId,
        CancellationToken cancellationToken = default)
    {
        var memberGuildCount = 0;
        var granted = 0;
        var alreadyHasRole = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var (guildId, guildConfig) in _configLoader.Value.GuildConfigs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var guild = _client.GetGuild(guildId);
            if (guild is null)
            {
                continue;
            }

            RestGuildUser guildUser;
            try
            {
                guildUser = await FetchGuildUserAsync(guildId, userId, cancellationToken);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
            {
                continue;
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
            {
                _logger.Warning(ex, "查询成员资格被拒绝(403): GuildId={GuildId}, UserId={UserId}", guildId, userId);
                continue;
            }

            memberGuildCount++;

            var role = guild.GetRole(guildConfig.StarLightRoleId);
            if (role is null)
            {
                failed++;
                errors.Add($"服务器 {guildId}: 配置的「星辉」身份组不存在");
                _logger.Warning("配置的星辉身份组不存在: GuildId={GuildId}, RoleId={RoleId}", guildId, guildConfig.StarLightRoleId);
                continue;
            }

            if (guildUser.RoleIds.Contains(role.Id))
            {
                alreadyHasRole++;
                continue;
            }

            try
            {
                await AddRoleAsync(guildUser, role, cancellationToken);
                granted++;
                _logger.Info("已发放星辉身份组: GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                    guildId, userId, role.Id);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
            {
                failed++;
                errors.Add($"服务器 {guildId}: 缺少管理身份组权限或身份组层级不足");
                _logger.Warning(ex, "发放星辉身份组被拒绝(403): GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                    guildId, userId, role.Id);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
            {
                failed++;
                errors.Add($"服务器 {guildId}: 配置的「星辉」身份组不存在");
                _logger.Warning(ex, "发放星辉身份组失败(404): GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                    guildId, userId, role.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"服务器 {guildId}: {ex.Message}");
                _logger.Error(ex, "发放星辉身份组失败: GuildId={GuildId}, UserId={UserId}, RoleId={RoleId}",
                    guildId, userId, role.Id);
            }
        }

        return new DmRoleClaimResult(memberGuildCount, granted, alreadyHasRole, failed, errors);
    }

    private Task<RestGuildUser> FetchGuildUserAsync(
        ulong guildId,
        ulong userId,
        CancellationToken cancellationToken)
    {
        return _httpRetryPolicy.ExecuteAsync(
            token => _rateLimiter.WriteAndWaitAsync(
                async _ => await _client.Rest.GetGuildUserAsync(guildId, userId),
                token),
            cancellationToken);
    }

    private Task AddRoleAsync(IGuildUser user, IRole role, CancellationToken cancellationToken)
    {
        return _httpRetryPolicy.ExecuteAsync(
            token => _rateLimiter.WriteAndWaitAsync(
                async _ => await user.AddRoleAsync(role, new RequestOptions { AuditLogReason = GrantAuditReason }),
                token),
            cancellationToken);
    }
}
