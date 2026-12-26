using System.Text;
using System.Text.Json;
using Discord;
using Discord.Interactions;
using Lunarium.Bot.DataCenter.DataFetcher;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Scheduler;
using Lunarium.Bot.DataCenter.UrlSignedInfoCache;
using Lunarium.Bot.DataCenter.Utils;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.AuthRuleEngine;
using Lunarium.Bot.Framework.RateLimiting;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;
using Polly.Retry;

namespace Lunarium.Bot.DataCenter.AppInteractionService;

[Group("维护命令", "BOT管理员维护命令")]
public class AdminCommands : InteractionModuleBase<SocketInteractionContext>
{
    private const int MaxMessageBodyLength = 3600;

    private readonly ILogger _logger;
    private readonly ILogger _auditLogger;
    private readonly DataCenterConfigLoader _configLoader;
    private readonly ThreadScanner _scanner;
    private readonly DataAnalysis _dataAnalysis;
    private readonly AnalysisAsyncJob _analysisJob;
    private readonly MembersScanner _membersScanner;
    private readonly UrlSignedInfoCacheService _urlSignedInfoCacheService;
    private readonly UrlSignedInfoCacheCheckAsyncJob _urlSignedInfoCacheCheckAsyncJob;
    private readonly UrlSignedInfoCacheSyncAsyncJob _urlSignedInfoCacheSyncAsyncJob;
    private readonly RateLimitedExecutor _rateLimitedExecutor;
    private readonly AsyncRetryPolicy _httpRetryPolicy;

    public AdminCommands(
        ILogger logger,
        DataCenterConfigLoader configLoader,
        ThreadScanner scanner,
        DataAnalysis dataAnalysis,
        AnalysisAsyncJob analysisJob,
        MembersScanner membersScanner,
        UrlSignedInfoCacheService urlSignedInfoCacheService,
        UrlSignedInfoCacheCheckAsyncJob urlSignedInfoCacheCheckAsyncJob,
        UrlSignedInfoCacheSyncAsyncJob urlSignedInfoCacheSyncAsyncJob,
        RateLimitedExecutor rateLimitedExecutor,
        [FromKeyedServices("HttpPolicy")] AsyncRetryPolicy httpRetryPolicy)
    {
        _logger = logger.ForContext("AppInteraction.AdminCommands");
        _auditLogger = logger.ForContext("Audit");
        _configLoader = configLoader;
        _scanner = scanner;
        _dataAnalysis = dataAnalysis;
        _analysisJob = analysisJob;
        _membersScanner = membersScanner;
        _urlSignedInfoCacheService = urlSignedInfoCacheService;
        _urlSignedInfoCacheCheckAsyncJob = urlSignedInfoCacheCheckAsyncJob;
        _urlSignedInfoCacheSyncAsyncJob = urlSignedInfoCacheSyncAsyncJob;
        _rateLimitedExecutor = rateLimitedExecutor;
        _httpRetryPolicy = httpRetryPolicy;
    }

    private async Task<bool> EnsureAdminAsync(string commandName)
    {
        var maintainerIds = _configLoader.Value.DeployerConfig.GetMaintainerIds();
        var guildIds = _configLoader.DeployGuildIds;
        var adminRoleIds = Context.Guild is not null
            && _configLoader.Value.GuildConfigs.TryGetValue(Context.Guild.Id, out var guildConfig)
            ? guildConfig.AdminRoleIds.ToHashSet()
            : new HashSet<ulong>();

        var failure = await RuleEngine.ValidateAsync(
            Context,
            new BaseRuleSet.MaintainerBypass(maintainerIds),
            new BaseRuleSet.RequireInGuild(guildIds),
            new BaseRuleSet.RequireAdminRole(adminRoleIds));

        if (failure is not null)
        {
            _logger.Warning(
                "鉴权失败: Command={Command}, GuildId={GuildId}, UserId={UserId}, Username={Username}",
                commandName,
                Context.Guild?.Id,
                Context.User?.Id,
                Context.User?.Username);
            await FollowupAsync(components: failure, allowedMentions: AllowedMentions.None, ephemeral: true);
            return false;
        }

        _logger.Info(
            "鉴权通过: Command={Command}, GuildId={GuildId}, UserId={UserId}, Username={Username}",
            commandName,
            Context.Guild?.Id,
            Context.User?.Id,
            Context.User?.Username);
        return true;
    }

    private void AuditOperation(string commandName, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            _auditLogger.Info(
                "AdminCommand: {Command}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}, Username={Username}",
                commandName,
                Context.Guild?.Id,
                Context.Channel?.Id,
                Context.User?.Id,
                Context.User?.Username);
        }
        else
        {
            _auditLogger.Info(
                "AdminCommand: {Command}, GuildId={GuildId}, ChannelId={ChannelId}, UserId={UserId}, Username={Username}, Detail={Detail}",
                commandName,
                Context.Guild?.Id,
                Context.Channel?.Id,
                Context.User?.Id,
                Context.User?.Username,
                detail);
        }
    }

    [SlashCommand("ping", "回复Pong消息")]
    public async Task PingAsync()
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("ping")) return;

        var websocketLatency = Context.Client.Latency;
        var followupMessage = await FollowupAsync(
            components: MessagePrefab.AnySuccess($"Pong! 🏓\nWebSocket延迟: {websocketLatency}ms", "### 延迟检测"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
        await FollowupAsync(
            components: MessagePrefab.AnySuccess($"{followupMessage.Id}", "### 消息 ID"),
            allowedMentions: AllowedMentions.None,
            ephemeral: true);
    }

    [SlashCommand("获取分析报告", "立即执行一次分析并上传分析报告")]
    public async Task GetAnalysisReportAsync(
        [Summary("显示热门标签", "是否在报告中包含热门标签统计")]
        bool showTags = false,
        [Summary("显示焦点帖子", "是否在报告中包含热门帖子链接")]
        bool showFocusPosts = false)
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("获取分析报告")) return;

        AuditOperation("获取分析报告", $"showTags={showTags}, showFocusPosts={showFocusPosts}");

        try
        {
            var reportBytes = await _dataAnalysis.GenerateAnalysisReportAsync(showTags, showFocusPosts);

            if (reportBytes is null || reportBytes.Length == 0)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyFail("分析过程没有产生任何数据，无法生成报告。", "### 生成失败"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            var reportTime = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8));
            string fileName = $"DataAnalysisReport_{reportTime:yyyyMMdd_HHmmss}.md";

            using var stream = new MemoryStream(reportBytes);
            var attachment = new FileAttachment(stream, fileName);

            await FollowupAsync(
                components: MessagePrefab.AnySuccess("报告生成完毕", "### 文件已上传"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
            await Context.Channel.SendFileAsync(attachment);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "获取分析报告时发生严重错误！");
            await FollowupAsync(
                components: MessagePrefab.FunctionFail("生成报告的过程中遇到了一个意想不到的问题，请检查日志。"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
    }

    [SlashCommand("立即分析", "立即执行一次分析并更新资源区信息")]
    public async Task StartAnalysisNwoReportAsync()
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("立即分析")) return;

        AuditOperation("立即分析");

        try
        {
            await _analysisJob.ExecuteAsync();
            await FollowupAsync(
                components: MessagePrefab.OperateSuccess("立即分析执行完毕"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "执行立即分析时发生严重错误！");
            await FollowupAsync(
                components: MessagePrefab.FunctionFail("执行分析的过程中遇到了一个意想不到的问题，请检查日志。"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
    }

    [SlashCommand("全扫描", "立即执行一次同步扫描（默认增量深挖）")]
    public async Task FullSyncScanAsync(
        [Summary("全量深挖", "true = 深挖全部帖子（约为增量的 6 倍耗时）；false = 只深挖脏集合、新增帖与曾软删的帖子")]
        bool full = false)
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("全扫描")) return;

        bool success = false;
        ScanMode mode = full ? ScanMode.Full : ScanMode.Incremental;
        string modeLabel = full ? "全量深挖" : "增量";
        AuditOperation("全扫描", $"mode={modeLabel}");

        var reporter = new ScanProgressReporter(Context, _logger, _rateLimitedExecutor, _httpRetryPolicy);
        try
        {
            await reporter.ReportStartAsync($"🚀 开始执行同步扫描任务（{modeLabel}）...", Color.Blue);

            await FollowupAsync(
                components: MessagePrefab.AnySuccess($"扫描模式: **{modeLabel}**\n正在后台执行同步操作，请查看进度卡片。", "### 任务已调度"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);

            await _scanner.SyncScanAsync(mode, reporter);
            success = true;
        }
        catch (Exception ex)
        {
            reporter.AppendLine($"同步扫描捕获异常: {ex.Message.Slice(1500)}");
            _logger.Error(ex, "扫描失败");
            success = false;
        }
        finally
        {
            if (success)
            {
                await reporter.ReportCompleteAsync(title: $"✅ 同步扫描任务成功（{modeLabel}）", color: Color.Green);
            }
            else
            {
                await reporter.ReportCompleteAsync(title: $"❌ 同步扫描任务失败（{modeLabel}）", color: Color.Red);
            }
        }
    }

    [SlashCommand("重载配置", "重新载入配置")]
    public async Task ReloadConfigAsync()
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("重载配置")) return;

        AuditOperation("重载配置");

        try
        {
            var reloadResult = _configLoader.ReloadWithSummary();
            if (reloadResult.Success)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnySuccess(reloadResult.Message.Slice(MaxMessageBodyLength, "..."), "### 配置更新成功"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
            }
            else
            {
                await FollowupAsync(
                    components: MessagePrefab.AnyFail(reloadResult.Message.Slice(MaxMessageBodyLength, "..."), "### 配置更新失败"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "重载配置命令失败");
            await FollowupAsync(
                components: MessagePrefab.AnyFail(ex.ToString().Slice(MaxMessageBodyLength, "..."), "### 重载配置失败"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
    }

    [SlashCommand("立即检查url缓存更新", "立即执行一次缓存更新检查任务")]
    public async Task UrlCacheCheckAsync()
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("立即检查url缓存更新")) return;

        AuditOperation("立即检查url缓存更新");

        try
        {
            await _urlSignedInfoCacheCheckAsyncJob.ExecuteAsync();
            await FollowupAsync(
                components: MessagePrefab.OperateSuccess("url缓存更新检查成功"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "url缓存更新检查失败");
            await FollowupAsync(
                components: MessagePrefab.AnyFail(ex.ToString().Slice(MaxMessageBodyLength, "..."), "### url缓存更新检查失败"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
    }

    [SlashCommand("立即同步url缓存", "立即从数据库全量重建 URL 签名桶计划")]
    public async Task UrlCacheSyncAsync()
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("立即同步url缓存")) return;

        AuditOperation("立即同步url缓存");

        try
        {
            await _urlSignedInfoCacheSyncAsyncJob.ExecuteAsync();
            await FollowupAsync(
                components: MessagePrefab.OperateSuccess("url缓存全量同步成功"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "url缓存全量同步失败");
            await FollowupAsync(
                components: MessagePrefab.AnyFail(ex.ToString().Slice(MaxMessageBodyLength, "..."), "### url缓存全量同步失败"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
    }

    [SlashCommand("立即同步用户与身份组信息", "立即执行一次同步用户信息和身份组信息")]
    public async Task SyncMembersAndRolesAsync()
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("立即同步用户与身份组信息")) return;

        AuditOperation("立即同步用户与身份组信息");

        bool success = false;
        var reporter = new ScanProgressReporter(Context, _logger, _rateLimitedExecutor, _httpRetryPolicy);

        try
        {
            // MembersScanner.SyncScanAsync(reporter) 内部已自行调用 ReportStartAsync，避免重复发送进度卡片。
            await FollowupAsync(
                components: MessagePrefab.AnySuccess("正在后台执行同步操作，请查看进度卡片。", "### 任务已调度"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);

            var resultStats = await _membersScanner.SyncScanAsync(reporter);
            reporter.AppendLine(resultStats);
            success = true;
        }
        catch (Exception ex)
        {
            reporter.AppendLine($"❌ 同步失败: {ex.Message.Slice(500)}");
            _logger.Error(ex, "同步用户与身份组信息失败");
            success = false;
        }
        finally
        {
            if (success)
            {
                await reporter.ReportCompleteAsync(title: "✅ 成员与身份组同步完成", color: Color.Green);
            }
            else
            {
                await reporter.ReportCompleteAsync(title: "❌ 成员与身份组同步失败", color: Color.Red);
            }
        }
    }

    [SlashCommand("导出url缓存", "导出当前内存中的所有URL签名缓存(JSONL)")]
    public async Task DumpUrlSignedInfoCacheAsync()
    {
        await DeferAsync(ephemeral: true);
        if (!await EnsureAdminAsync("导出url缓存")) return;

        AuditOperation("导出url缓存");

        try
        {
            var items = _urlSignedInfoCacheService.GetAllItemsSnapshot();

            if (items.Count == 0)
            {
                await FollowupAsync(
                    components: MessagePrefab.AnySuccess("当前内存中没有任何 URL 签名信息。", "### 缓存为空"),
                    allowedMentions: AllowedMentions.None,
                    ephemeral: true);
                return;
            }

            using var stream = new MemoryStream();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));

            foreach (HourlyBucketSerializedObject item in items)
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(item, new JsonSerializerOptions { WriteIndented = false }));
            }

            await writer.FlushAsync();
            stream.Position = 0;

            string fileName = $"UrlCache_Dump_{DateTime.Now:yyyyMMdd_HHmmss}.jsonl";
            await FollowupWithFileAsync(
                stream,
                fileName,
                text: $"✅ 导出成功，共 {items.Count} 条数据。",
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出URL缓存失败");
            await FollowupAsync(
                components: MessagePrefab.AnyFail(ex.Message.Slice(MaxMessageBodyLength, "..."), "### 导出失败"),
                allowedMentions: AllowedMentions.None,
                ephemeral: true);
        }
    }
}
