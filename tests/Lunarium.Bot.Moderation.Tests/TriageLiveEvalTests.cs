using System.Text.Json;
using Lunarium.Bot.AI;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Moderation.Detection;
using Lunarium.Bot.Moderation.Enforcement;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Bot.Moderation.Triage;
using Lunarium.Common.Net;
using Lunarium.Common.Storage;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Lunarium.Bot.Moderation.Tests;

/// <summary>未开启 <c>LUNARIUM_RUN_LIVE_EVAL=1</c> 时在测试发现阶段标记为 Skipped，而不是静默通过。</summary>
public sealed class LiveEvalFactAttribute : FactAttribute
{
    public LiveEvalFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUNARIUM_RUN_LIVE_EVAL"), "1", StringComparison.Ordinal))
        {
            Skip = "Set LUNARIUM_RUN_LIVE_EVAL=1 to execute live evaluation.";
        }
    }
}

/// <summary>
/// 基于拉回的真实生产样本（<c>data-analyzer/moderation/DocumentStore/</c>）与真实 DeepSeek API 的离线回放评测。
/// <para>
/// 仅在显式设置环境变量 <c>LUNARIUM_RUN_LIVE_EVAL=1</c> 时运行；日常 <c>dotnet test</c> 显示为跳过，不消耗 API 额度。
/// 如需做回归门禁，可设置 <c>LUNARIUM_LIVE_EVAL_BASELINE</c> 指向上一份报告，禁止任何 Escalate → Dismiss 退步。
/// 可通过 <c>LUNARIUM_LIVE_EVAL_EXTRA_WINDOWS</c> 传入额外滑窗文件（按 <c>:</c>/<c>,</c>/<c>;</c> 分隔），自动与主滑窗取并集；
/// 可用 <c>LUNARIUM_LIVE_EVAL_CONCURRENCY</c> 控制并发请求数（默认全部案例并发）。
/// </para>
/// <para>
/// 注意：回放按截止时间过滤消息、删除状态与违规账本，但缓存不保存可变历史版本（如 2 分钟连发撤销标记、帖子标题/楼主变更），
/// 因此属于近似当时视角，不等同于严格事件溯源复现。
/// </para>
/// </summary>
public sealed class TriageLiveEvalTests(ITestOutputHelper output)
{
    [LiveEvalFact]
    [Trait("Category", "LiveEval")]
    public async Task ReplayRealCases_CompareNewTriageAgainstBaseline()
    {

        var repoRoot = LocateRepoRoot();
        var apiKey = ReadDeepSeekApiKey(Path.Combine(repoRoot, "tests", "environment", "apikey.env"));
        Assert.False(string.IsNullOrWhiteSpace(apiKey), "未能从 tests/environment/apikey.env 读取到 DEEPSEEK_API_KEY");

        var dataDir = Path.Combine(repoRoot, "data-analyzer", "moderation", "DocumentStore");
        var casesPath = Path.Combine(dataDir, "ModerationCases.json");
        var windowPath = Path.Combine(dataDir, "ModerationMessageWindow.json");
        var ledgerPath = Path.Combine(dataDir, "ModerationViolationLedger.json");
        Assert.True(File.Exists(casesPath), $"缺少案例数据: {casesPath}");
        Assert.True(File.Exists(windowPath), $"缺少滑窗数据: {windowPath}");
        Assert.True(File.Exists(ledgerPath), $"缺少违规账本数据: {ledgerPath}");

        var caseDoc = JsonSerializer.Deserialize(File.ReadAllText(casesPath), ModerationJsonContext.Relaxed.ModerationCaseDocument)!;
        var windowPaths = ResolveWindowPaths(windowPath);
        var mergedWindow = MergeWindowDocuments(windowPaths);
        var mode = Environment.GetEnvironmentVariable("LUNARIUM_LIVE_EVAL_MODE") ?? "trigger_time";
        var caseFilterRaw = Environment.GetEnvironmentVariable("LUNARIUM_LIVE_EVAL_CASES");
        var caseFilter = string.IsNullOrWhiteSpace(caseFilterRaw)
            ? null
            : caseFilterRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(int.Parse)
                .ToHashSet();
        var concurrencyRaw = Environment.GetEnvironmentVariable("LUNARIUM_LIVE_EVAL_CONCURRENCY");
        var concurrency = int.TryParse(concurrencyRaw, out var parsedConcurrency) && parsedConcurrency > 0
            ? parsedConcurrency
            : 64;

        var tempDir = Path.Combine(Path.GetTempPath(), $"lunarium-live-eval-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var logger = new LoggerBuilder().SetLoggerName($"LiveEval-{Guid.NewGuid():N}").Build();
        try
        {
            // 将主滑窗与额外滑窗并集写入隔离临时目录（兼容 DocumentStore 的两种落盘路径），绝不修改原文件
            var evalDocDir = Path.Combine(tempDir, "DocumentStore");
            Directory.CreateDirectory(evalDocDir);
            var mergedWindowJson = JsonSerializer.Serialize(mergedWindow, ModerationJsonContext.Relaxed.MessageWindowDocument);
            File.WriteAllText(Path.Combine(evalDocDir, "EvalWindow.json"), mergedWindowJson);
            File.WriteAllText(Path.Combine(tempDir, "EvalWindow.json"), mergedWindowJson);
            File.Copy(ledgerPath, Path.Combine(evalDocDir, "EvalLedger.json"));
            File.Copy(ledgerPath, Path.Combine(tempDir, "EvalLedger.json"));
            var cfgPath = Path.Combine(tempDir, "appsettings.json");
            File.WriteAllText(cfgPath, """
                {
                  "DeployerConfig": { "DeployerIds": [1], "PrimaryMaintainerId": 1, "LogChannelId": 0 },
                  "AiConfig": {
                    "Enabled": true,
                    "BaseUrl": "https://api.deepseek.com",
                    "DefaultModel": "deepseek-flash",
                    "ReasoningEffort": "Low",
                    "RequestTimeoutSeconds": 120,
                    "MaxRetries": 2
                  },
                  "RpcConfig": {
                    "Remote": { "Archive": { "Host": "127.0.0.1", "Port": 52002 } }
                  },
                  "GuildConfigs": {
                    "1291925535324110879": {
                      "MonitorForumChannelIds": [],
                      "StaffRoleIds": [1],
                      "ReviewChannelId": 1
                    }
                  }
                }
                """);

            var configLoader = new ConfigLoader<ModerationConfig>(logger, cfgPath);
            await using var msgStore = new DocumentStore<MessageWindowDocument>(
                "EvalWindow", ModerationJsonContext.Relaxed.MessageWindowDocument, ex => logger.Error(ex, "err"), true, tempDir);
            await using var ledgerStore = new DocumentStore<ViolationLedgerDocument>(
                "EvalLedger", ModerationJsonContext.Relaxed.ViolationLedgerDocument, ex => logger.Error(ex, "err"), true, tempDir);
            await using var cache = new ForumMessageCache(logger, msgStore, TimeSpan.FromMinutes(30), pruneOnLoad: false);
            await using var ledger = new ViolationLedgerService(logger, ledgerStore);

            var proxyUrl = ProxyUrl.FromEnvironment();
            var services = new ServiceCollection()
                .AddSingleton(logger)
                .AddLunariumAi(proxyUrl, _ => configLoader.Value.AiConfig)
                .BuildServiceProvider();

            await using (services)
            {
                services.GetRequiredService<IAiKeyConfigurator>().SetApiKey(apiKey!);
                var runner = services.GetRequiredService<IAiAgentRunner>();
                var triageService = new ModerationTriageService(logger, configLoader, runner, cache, ledger);

                var targets = caseDoc.Cases
                    .Where(c => caseFilter is null || caseFilter.Contains(c.CaseId))
                    .OrderBy(c => c.CaseId)
                    .ToList();

                var results = new List<object>(targets.Count);
                var evaluatedOutcomes = new List<(int CaseId, string Decision, bool Fallback, string Summary)>();
                output.WriteLine($"LiveEval windows={windowPaths.Count} messages={mergedWindow.Guilds.Sum(g => g.Messages.Count)} cases={targets.Count} concurrency={Math.Min(concurrency, Math.Max(1, targets.Count))}");

                using var gate = new SemaphoreSlim(concurrency, concurrency);
                var replayTasks = targets.Select(async c =>
                {
                    var cutoff = string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase)
                        ? (DateTimeOffset?)null
                        : c.CreatedAt;

                    await gate.WaitAsync();
                    try
                    {
                        var trigger = ReconstructInitialTrigger(c, cutoff);
                        if (trigger is null)
                        {
                            return new CaseEvalResult(c, cutoff, null, null, "截止时间前无可重建证据");
                        }

                        if (!HasReplayCoverage(cache, c.GuildId, c.TargetUserId, trigger, cutoff))
                        {
                            return new CaseEvalResult(c, cutoff, null, null, "滚动消息窗口未覆盖该案例的触发时刻证据");
                        }

                        var outcome = await triageService.EvaluateAsync(trigger, cleanResetDays: 7, snapshotCutoff: cutoff, CancellationToken.None);
                        return new CaseEvalResult(c, cutoff, trigger, outcome, null);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToList();

                var caseEvaluations = await Task.WhenAll(replayTasks);

                foreach (var item in caseEvaluations)
                {
                    var c = item.Case;
                    if (item.SkipReason is not null)
                    {
                        var detail = item.SkipReason == "截止时间前无可重建证据"
                            ? $"no evidence at/before cutoff {item.Cutoff:O}"
                            : $"rolling message window does not cover case at {item.Cutoff:O}";
                        output.WriteLine($"M-{c.CaseId:D5} {c.TargetDisplayName} | SKIP: {detail}");
                        results.Add(new
                        {
                            c.CaseId,
                            User = c.TargetDisplayName,
                            c.TargetUserId,
                            c.IsOpViolation,
                            Mode = mode,
                            Skipped = true,
                            SkipReason = item.SkipReason,
                        });
                        continue;
                    }

                    var trigger = item.Trigger!;
                    var outcome = item.Outcome!;
                    var oldTriage = c.Triage;
                    var newTriage = outcome.Snapshot;
                    evaluatedOutcomes.Add((c.CaseId, newTriage.Decision.ToString(), newTriage.AiFallback, newTriage.Summary));

                    output.WriteLine(
                        $"M-{c.CaseId:D5} {c.TargetDisplayName} | " +
                        $"OLD: {oldTriage?.Decision}/{oldTriage?.Confidence} anti={oldTriage?.AntiEvasionSuspected} fb={oldTriage?.AiFallback} T={oldTriage?.TurnsUsed} | " +
                        $"NEW: {newTriage.Decision}/{newTriage.Confidence} esc={outcome.ShouldEscalate} anti={newTriage.AntiEvasionSuspected} fb={newTriage.AiFallback} T={newTriage.TurnsUsed} | {newTriage.TokenSummary}");
                    output.WriteLine($"  NEW_SUM: {newTriage.Summary}");
                    if (!string.IsNullOrWhiteSpace(newTriage.AntiEvasionNote))
                    {
                        output.WriteLine($"  NEW_ANTI: {newTriage.AntiEvasionNote}");
                    }

                    results.Add(new
                    {
                        c.CaseId,
                        User = c.TargetDisplayName,
                        c.TargetUserId,
                        c.IsOpViolation,
                        InitialRule = trigger.MatchedRules[0].ToString(),
                        Mode = mode,
                        Old = new
                        {
                            Decision = oldTriage?.Decision.ToString(),
                            Confidence = oldTriage?.Confidence.ToString(),
                            oldTriage?.AntiEvasionSuspected,
                            oldTriage?.AiFallback,
                            oldTriage?.TurnsUsed,
                            oldTriage?.TokenSummary,
                            oldTriage?.ToolTraceSummary,
                            oldTriage?.Summary,
                        },
                        New = new
                        {
                            Decision = newTriage.Decision.ToString(),
                            Confidence = newTriage.Confidence.ToString(),
                            outcome.ShouldEscalate,
                            newTriage.AntiEvasionSuspected,
                            newTriage.AntiEvasionNote,
                            newTriage.AiFallback,
                            newTriage.FallbackReason,
                            newTriage.TurnsUsed,
                            newTriage.TokenSummary,
                            newTriage.ToolTraceSummary,
                            newTriage.Summary,
                        },
                    });
                }

                var reportOut = Environment.GetEnvironmentVariable("LUNARIUM_LIVE_EVAL_OUT");
                if (!string.IsNullOrWhiteSpace(reportOut))
                {
                    var dir = Path.GetDirectoryName(reportOut);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    File.WriteAllText(reportOut, JsonSerializer.Serialize(results, new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    }));
                }

                Assert.True(targets.Count > 0, "未匹配到任何待评测案例，请检查 LUNARIUM_LIVE_EVAL_CASES / 案例数据。");
                Assert.True(evaluatedOutcomes.Count > 0, "所有案例在截止时间前均缺少可重建证据，无法完成评测。");
                Assert.True(evaluatedOutcomes.Any(o => !o.Fallback), "所有评测样本均触发 AI 降级，疑似 API 配置或服务异常。");
                Assert.All(evaluatedOutcomes, o => Assert.False(string.IsNullOrWhiteSpace(o.Summary), $"Case {o.CaseId} 返回空 Summary。"));

                var baselinePath = Environment.GetEnvironmentVariable("LUNARIUM_LIVE_EVAL_BASELINE");
                if (!string.IsNullOrWhiteSpace(baselinePath))
                {
                    Assert.True(File.Exists(baselinePath), $"基线报告不存在: {baselinePath}");
                    using var baselineDoc = JsonDocument.Parse(File.ReadAllText(baselinePath));
                    Assert.Equal(JsonValueKind.Array, baselineDoc.RootElement.ValueKind);

                    var baselineDecisions = new Dictionary<int, string>();
                    foreach (var item in baselineDoc.RootElement.EnumerateArray())
                    {
                        if (!item.TryGetProperty("CaseId", out var idEl)
                            || !item.TryGetProperty("New", out var newEl)
                            || newEl.ValueKind != JsonValueKind.Object
                            || !newEl.TryGetProperty("Decision", out var decisionEl)
                            || decisionEl.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        baselineDecisions[idEl.GetInt32()] = decisionEl.GetString() ?? string.Empty;
                    }

                    var regressions = evaluatedOutcomes
                        .Where(o => baselineDecisions.TryGetValue(o.CaseId, out var before)
                                    && string.Equals(before, "Escalate", StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(o.Decision, "Dismiss", StringComparison.OrdinalIgnoreCase))
                        .Select(o => $"M-{o.CaseId:D5}")
                        .ToList();
                    Assert.True(regressions.Count == 0,
                        $"发现 Escalate → Dismiss 回归: {string.Join(", ", regressions)}");
                }
            }
        }
        finally
        {
            if (logger is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }

            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static List<string> ResolveWindowPaths(string primaryWindowPath)
    {
        var paths = new List<string> { primaryWindowPath };
        var extraRaw = Environment.GetEnvironmentVariable("LUNARIUM_LIVE_EVAL_EXTRA_WINDOWS");
        if (string.IsNullOrWhiteSpace(extraRaw))
        {
            return paths;
        }

        foreach (var raw in extraRaw.Split([Path.PathSeparator, ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Directory.Exists(raw) ? Path.Combine(raw, "ModerationMessageWindow.json") : raw;
            Assert.True(File.Exists(candidate), $"缺少额外滑窗数据: {candidate}");
            paths.Add(candidate);
        }

        return paths;
    }

    private static MessageWindowDocument MergeWindowDocuments(IReadOnlyList<string> windowPaths)
    {
        var guildStates = new Dictionary<ulong, GuildMergeState>();

        foreach (var path in windowPaths)
        {
            var document = JsonSerializer.Deserialize(
                File.ReadAllText(path),
                ModerationJsonContext.Relaxed.MessageWindowDocument)!;
            foreach (var guild in document.Guilds ?? [])
            {
                if (!guildStates.TryGetValue(guild.GuildId, out var state))
                {
                    state = new GuildMergeState(guild.GuildId);
                    guildStates[guild.GuildId] = state;
                }

                foreach (var thread in guild.Threads ?? [])
                {
                    if (!state.Threads.TryGetValue(thread.ThreadId, out var existing)
                        || thread.UpdatedAt >= existing.UpdatedAt)
                    {
                        state.Threads[thread.ThreadId] = thread;
                    }
                }

                foreach (var message in guild.Messages ?? [])
                {
                    if (!state.Messages.TryGetValue(message.MessageId, out var existing)
                        || (existing.DeletedAt is null && message.DeletedAt is not null)
                        || (existing.DeletedAt is { } oldDel && message.DeletedAt is { } newDel && newDel > oldDel)
                        || (!existing.IsLowInfoRevokedByBurst && message.IsLowInfoRevokedByBurst))
                    {
                        state.Messages[message.MessageId] = message;
                    }
                }

                foreach (var check in guild.PendingGhostChecks ?? [])
                {
                    if (!state.PendingChecks.TryGetValue(check.MessageId, out var existing)
                        || check.Deadline > existing.Deadline)
                    {
                        state.PendingChecks[check.MessageId] = check;
                    }
                }

                foreach (var ghost in guild.ConfirmedGhostBumps ?? [])
                {
                    if (!state.ConfirmedGhosts.TryGetValue(ghost.MessageId, out var existing)
                        || ghost.ConfirmedAt > existing.ConfirmedAt)
                    {
                        state.ConfirmedGhosts[ghost.MessageId] = ghost;
                    }
                }
            }
        }

        return new MessageWindowDocument
        {
            SchemaVersion = 1,
            Guilds = guildStates.Values
                .Select(state => new MessageWindowGuildBucket
                {
                    GuildId = state.GuildId,
                    Threads = state.Threads.Values.OrderBy(t => t.ThreadId).ToList(),
                    Messages = state.Messages.Values.OrderBy(m => m.CreatedAt).ThenBy(m => m.MessageId).ToList(),
                    PendingGhostChecks = state.PendingChecks.Values.OrderBy(c => c.Deadline).ToList(),
                    ConfirmedGhostBumps = state.ConfirmedGhosts.Values.OrderBy(g => g.DeletedAt).ToList(),
                })
                .ToList(),
        };
    }

    private static bool HasReplayCoverage(
        ForumMessageCache cache,
        ulong guildId,
        ulong targetUserId,
        DetectionTrigger trigger,
        DateTimeOffset? cutoff)
    {
        var hasEvidenceInWindow = trigger.EvidenceMessageIds.Any(messageId =>
            cache.GetMessage(guildId, messageId) is { } message
            && (cutoff is null || message.CreatedAt <= cutoff.Value));
        if (!hasEvidenceInWindow)
        {
            return false;
        }

        var anchor = cutoff ?? DateTimeOffset.UtcNow;
        var recentTargetMessages = cache.GetUserRecentMessages(
            guildId,
            targetUserId,
            anchor.AddHours(-24),
            until: cutoff);
        return recentTargetMessages.Count > 0;
    }

    private static DetectionTrigger? ReconstructInitialTrigger(ModerationCase c, DateTimeOffset? cutoff)
    {
        var initialSummary = c.TriggerSummary.Split('；', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim()
                             ?? c.TriggerSummary;
        var initialEvidences = cutoff is { } cut
            ? c.EvidenceSnapshots.Where(e => e.CreatedAt <= cut).ToList()
            : c.EvidenceSnapshots.ToList();
        if (initialEvidences.Count == 0)
        {
            // 历史回放时绝不回退使用 cutoff 之后的证据，否则会向模型泄漏未来信息。
            return null;
        }

        var initialThreads = initialEvidences.Select(e => e.ThreadId).Distinct().ToList();
        if (initialThreads.Count == 0)
        {
            initialThreads = [.. c.InvolvedThreadIds];
        }

        var firstRule = c.TriggeredRules.FirstOrDefault();
        var isOpInitial = firstRule is ModerationRuleKind.OpHighFreqSelfBump or ModerationRuleKind.OpGhostBump;
        var lastEv = initialEvidences.OrderBy(e => e.CreatedAt).Last();

        return new DetectionTrigger
        {
            GuildId = c.GuildId,
            UserId = c.TargetUserId,
            UserDisplayName = c.TargetDisplayName,
            IsOpViolation = isOpInitial,
            MatchedRules = [firstRule],
            InvolvedThreadIds = initialThreads,
            EvidenceMessageIds = initialEvidences.Select(e => e.MessageId).Distinct().ToList(),
            TriggerThreadId = lastEv.ThreadId,
            TriggerMessageId = lastEv.MessageId,
            DetectedAt = cutoff ?? c.LastUpdatedAt,
            Summary = initialSummary,
        };
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Lunarium.Bot.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("无法从测试输出目录向上定位仓库根目录 Lunarium.Bot.slnx");
    }

    private static string? ReadDeepSeekApiKey(string envFilePath)
    {
        if (!File.Exists(envFilePath))
        {
            return null;
        }

        foreach (var rawLine in File.ReadAllLines(envFilePath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            if (!string.Equals(key, "DEEPSEEK_API_KEY", StringComparison.Ordinal))
            {
                continue;
            }

            var val = line[(eq + 1)..].Trim().Trim('"', '\'');
            return string.IsNullOrWhiteSpace(val) ? null : val;
        }

        return null;
    }
    private sealed record CaseEvalResult(
        ModerationCase Case,
        DateTimeOffset? Cutoff,
        DetectionTrigger? Trigger,
        TriageOutcome? Outcome,
        string? SkipReason);

    private sealed class GuildMergeState(ulong guildId)
    {
        public ulong GuildId { get; } = guildId;
        public Dictionary<ulong, CachedThreadMeta> Threads { get; } = [];
        public Dictionary<ulong, CachedForumMessage> Messages { get; } = [];
        public Dictionary<ulong, PendingGhostCheck> PendingChecks { get; } = [];
        public Dictionary<ulong, ConfirmedGhostBump> ConfirmedGhosts { get; } = [];
    }

}
