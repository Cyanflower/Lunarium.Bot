using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using Lunarium.Bot.DataCenter.Database;
using Lunarium.Bot.DataCenter.Health;
using Lunarium.Bot.DataCenter.Models;
using Lunarium.Bot.DataCenter.Rpc;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Proto.DataCenter;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;
using Lunarium.Scheduler;

namespace Lunarium.Bot.DataCenter.Tests;

public sealed class DataCenterRpcTests
{
    private const string Token = "dc-test-internal-token";

    [Fact]
    public async Task Healthz_DoesNotRequireAuth_ReturnsOk()
    {
        await using var harness = RpcHarness.Start(new FakeWorkUpdateService());

        using var response = await harness.Http.GetAsync("/healthz");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.TryGetProperty("timestamp", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-token")]
    public async Task WorkUpdated_InvalidOrMissingToken_Returns401WithMessageOnly(string? tokenHeader)
    {
        var service = new FakeWorkUpdateService();
        await using var harness = RpcHarness.Start(service);

        using var response = await harness.PostRawJsonAsync(
            """{"threadId":1001,"authorId":2002,"sequenceId":"seq-401"}""",
            tokenHeader);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        AssertMessageOnly(body);
        Assert.Equal(0, service.Calls);
    }

    [Theory]
    [InlineData("""{"threadId":1337465200609202318,"authorId":867658156510150716,"sequenceId":"seq-int","messageId":1586278866832457729}""")]
    [InlineData("""{"threadId":"1337465200609202318","authorId":"867658156510150716","sequenceId":"seq-str","messageId":"1586278866832457729"}""")]
    public async Task WorkUpdated_ValidRequest_Returns200CamelCaseWithoutMessage(string jsonPayload)
    {
        var updatedAt = new DateTimeOffset(2026, 12, 27, 1, 2, 3, TimeSpan.Zero);
        var service = new FakeWorkUpdateService
        {
            Handler = (req, seq, _) => Task.FromResult(new WorkUpdateOutcome(
                HttpStatusCode.OK,
                new WorkUpdatedResponse
                {
                    Updated = true,
                    ThreadId = req.ThreadId,
                    AuthorId = req.AuthorId,
                    SequenceId = seq,
                    UpdateCount = 5,
                    UpdatedAt = updatedAt,
                    UpdatedJumpUrl = $"https://discord.com/channels/1/{req.ThreadId}/{req.MessageId}",
                })),
        };
        await using var harness = RpcHarness.Start(service);

        using var response = await harness.PostRawJsonAsync(jsonPayload, Token);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("updated").GetBoolean());
        Assert.Equal(1337465200609202318UL, root.GetProperty("threadId").GetUInt64());
        Assert.Equal(867658156510150716UL, root.GetProperty("authorId").GetUInt64());
        Assert.Equal(5, root.GetProperty("updateCount").GetInt32());
        Assert.Equal("https://discord.com/channels/1/1337465200609202318/1586278866832457729",
            root.GetProperty("updatedJumpUrl").GetString());
        Assert.False(root.TryGetProperty("message", out _));
        Assert.Equal(1, service.Calls);
    }

    [Fact]
    public async Task WorkUpdated_SameSequenceId_IsIdempotent()
    {
        var service = new FakeWorkUpdateService();
        await using var harness = RpcHarness.Start(service);
        const string payload = """{"threadId":1001,"authorId":2002,"sequenceId":"seq-idemp"}""";

        using var first = await harness.PostRawJsonAsync(payload, Token);
        var firstBody = await first.Content.ReadAsStringAsync();
        using var second = await harness.PostRawJsonAsync(payload, Token);
        var secondBody = await second.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(firstBody, secondBody);
        Assert.Equal(1, service.Calls);
    }

    [Fact]
    public async Task WorkUpdated_InvalidRequests_Return400MessageOnly_AndAreNotCached()
    {
        var longSeq = new string('a', 129);
        var longUrl = "https://example.com/" + new string('x', 500);
        string[] badPayloads =
        [
            "{bad-json",
            """{"threadId":1001,"authorId":2002,"sequenceId":"   "}""",
            $$"""{"threadId":1001,"authorId":2002,"sequenceId":"{{longSeq}}"}""",
            """{"threadId":0,"authorId":2002,"sequenceId":"seq-zero-thread"}""",
            """{"threadId":1001,"authorId":0,"sequenceId":"seq-zero-author"}""",
            """{"threadId":1001,"authorId":2002,"sequenceId":"seq-zero-msg","messageId":0}""",
            """{"threadId":1001,"authorId":2002,"sequenceId":"seq-bad-scheme","updatedJumpUrl":"ftp://example.com/a"}""",
            """{"threadId":1001,"authorId":2002,"sequenceId":"seq-rel-url","updatedJumpUrl":"/channels/1/2/3"}""",
            $$"""{"threadId":1001,"authorId":2002,"sequenceId":"seq-long-url","updatedJumpUrl":"{{longUrl}}"}""",
        ];

        var service = new FakeWorkUpdateService();
        await using var harness = RpcHarness.Start(service);

        foreach (var payload in badPayloads)
        {
            using var first = await harness.PostRawJsonAsync(payload, Token);
            var firstBody = await first.Content.ReadAsStringAsync();
            using var second = await harness.PostRawJsonAsync(payload, Token);
            var secondBody = await second.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
            AssertMessageOnly(firstBody);
            AssertMessageOnly(secondBody);
            Assert.DoesNotContain("\\u", firstBody);
        }

        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public async Task WorkUpdated_NotFound_Returns404MessageOnly_AndIsNotCached()
    {
        var service = new FakeWorkUpdateService
        {
            Handler = (req, _, _) => Task.FromResult(new WorkUpdateOutcome(
                HttpStatusCode.NotFound,
                new WorkUpdatedResponse { Message = $"未找到帖子 {req.ThreadId}" })),
        };
        await using var harness = RpcHarness.Start(service);
        const string payload = """{"threadId":999,"authorId":2002,"sequenceId":"seq-404"}""";

        using var first = await harness.PostRawJsonAsync(payload, Token);
        var firstBody = await first.Content.ReadAsStringAsync();
        using var second = await harness.PostRawJsonAsync(payload, Token);
        var secondBody = await second.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        Assert.Equal("{\"message\":\"未找到帖子 999\"}", firstBody);
        Assert.Equal(firstBody, secondBody);
        Assert.Equal(2, service.Calls);
    }

    [Fact]
    public async Task WorkUpdated_UnhandledException_Returns500ReportsIncident_AndResolvesOnRecovery()
    {
        var shouldFail = true;
        var service = new FakeWorkUpdateService
        {
            Handler = (req, seq, _) =>
            {
                if (shouldFail)
                {
                    throw new InvalidOperationException("模拟异常");
                }

                return Task.FromResult(new WorkUpdateOutcome(
                    HttpStatusCode.OK,
                    new WorkUpdatedResponse
                    {
                        Updated = true,
                        ThreadId = req.ThreadId,
                        AuthorId = req.AuthorId,
                        SequenceId = seq,
                        UpdateCount = 1,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        UpdatedJumpUrl = "https://discord.com/channels/1/1001/2",
                    }));
            },
        };
        var reporter = new RecordingHealthReporter();
        await using var harness = RpcHarness.Start(service, reporter);
        const string payload = """{"threadId":1001,"authorId":2002,"sequenceId":"seq-500-recover"}""";

        using var failed = await harness.PostRawJsonAsync(payload, Token);
        var failedBody = await failed.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("{\"message\":\"服务内部错误\"}", failedBody);
        Assert.Contains(reporter.Reported, r =>
            r.Category == "Rpc"
            && r.Severity == IncidentSeverity.Error
            && r.DedupeKey == "rpc-work-updated");

        shouldFail = false;
        using var recovered = await harness.PostRawJsonAsync(payload, Token);
        var recoveredBody = await recovered.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        using var doc = JsonDocument.Parse(recoveredBody);
        Assert.True(doc.RootElement.GetProperty("updated").GetBoolean());
        Assert.Equal(2, service.Calls);
        Assert.Contains(reporter.Resolved, r =>
            r.Category == "Rpc"
            && r.DedupeKey == "rpc-work-updated");
    }

    [Fact]
    public void ResolveEffectiveUpdateFields_JumpUrlPrecedence_AndFallbacks()
    {
        var now = new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
        var post = new DatabaseService.PostWorkUpdateTarget(
            ThreadId: 200,
            AuthorId: 300,
            ChannelId: 400,
            GuildId: 100,
            JumpUrl: "https://discord.com/channels/100/200/root",
            UpdatedAt: new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero),
            UpdatedJumpUrl: "https://discord.com/channels/100/200/prev",
            UpdateCount: 2,
            IsDeleted: false);

        // 1) UpdatedJumpUrl 优先于 MessageId
        var r1 = WorkUpdateService.ResolveEffectiveUpdateFields(
            post,
            new WorkUpdatedRequest
            {
                ThreadId = 200,
                AuthorId = 300,
                SequenceId = "s1",
                MessageId = 999,
                UpdatedJumpUrl = "  https://discord.com/channels/100/200/custom  ",
            },
            now);
        Assert.Equal("https://discord.com/channels/100/200/custom", r1.EffectiveJumpUrl);
        Assert.Equal(now, r1.EffectiveUpdatedAt);
        Assert.False(r1.IsProxyOwner);

        // 2) 未传 UpdatedJumpUrl 但传了 MessageId：自动拼接
        var r2 = WorkUpdateService.ResolveEffectiveUpdateFields(
            post,
            new WorkUpdatedRequest
            {
                ThreadId = 200,
                AuthorId = 301,
                SequenceId = "s2",
                MessageId = 999,
            },
            now);
        Assert.Equal("https://discord.com/channels/100/200/999", r2.EffectiveJumpUrl);
        Assert.True(r2.IsProxyOwner);

        // 3) 两者都未传：保留 post.UpdatedJumpUrl
        var r3 = WorkUpdateService.ResolveEffectiveUpdateFields(
            post,
            new WorkUpdatedRequest
            {
                ThreadId = 200,
                AuthorId = 300,
                SequenceId = "s3",
            },
            now);
        Assert.Equal("https://discord.com/channels/100/200/prev", r3.EffectiveJumpUrl);

        // 4) post.UpdatedJumpUrl 为空时回落 post.JumpUrl
        var postWithoutUpdatedUrl = post with { UpdatedJumpUrl = null };
        var r4 = WorkUpdateService.ResolveEffectiveUpdateFields(
            postWithoutUpdatedUrl,
            new WorkUpdatedRequest
            {
                ThreadId = 200,
                AuthorId = 300,
                SequenceId = "s4",
            },
            now);
        Assert.Equal("https://discord.com/channels/100/200/root", r4.EffectiveJumpUrl);
    }

    [Fact]
    public void ResolveEffectiveUpdateFields_SameUpdatedAt_BumpsByOneMicrosecond()
    {
        var sameTime = new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.FromHours(8));
        var post = new DatabaseService.PostWorkUpdateTarget(
            ThreadId: 200,
            AuthorId: 300,
            ChannelId: 400,
            GuildId: 100,
            JumpUrl: "https://discord.com/channels/100/200/root",
            UpdatedAt: sameTime.ToUniversalTime(),
            UpdatedJumpUrl: null,
            UpdateCount: 1,
            IsDeleted: false);

        var result = WorkUpdateService.ResolveEffectiveUpdateFields(
            post,
            new WorkUpdatedRequest
            {
                ThreadId = 200,
                AuthorId = 300,
                SequenceId = "s-same-time",
                UpdatedAt = sameTime,
            },
            sameTime.AddMinutes(5));

        Assert.Equal(sameTime.ToUniversalTime() + TimeSpan.FromMicroseconds(1), result.EffectiveUpdatedAt);
        Assert.Equal(TimeSpan.Zero, result.EffectiveUpdatedAt.Offset);
    }

    [Fact]
    public void PendingWorkUpdateMessageTracker_RetainsUntilComplete_IgnoresZero_ExpiresAndEvictsOldest()
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var tracker = new PendingWorkUpdateMessageTracker(
            ttl: TimeSpan.FromMinutes(5),
            maxEntries: 2,
            utcNow: () => now);

        // 0 ID 忽略
        tracker.MarkPending(0);
        Assert.False(tracker.IsPending(0));
        tracker.Complete(0);
        Assert.Equal(0, tracker.Count);

        // 登记后多次 IsPending 均返回 true（DB 重试安全），直至 Complete 移除
        tracker.MarkPending(101);
        Assert.True(tracker.IsPending(101));
        Assert.True(tracker.IsPending(101));
        tracker.Complete(101);
        Assert.False(tracker.IsPending(101));
        Assert.Equal(0, tracker.Count);

        // 超 maxEntries 时按最早过期淘汰
        tracker.MarkPending(1);
        now = now.AddMinutes(1);
        tracker.MarkPending(2);
        now = now.AddMinutes(1);
        tracker.MarkPending(3);
        Assert.Equal(2, tracker.Count);
        Assert.False(tracker.IsPending(1));
        Assert.True(tracker.IsPending(2));
        Assert.True(tracker.IsPending(3));

        // TTL 过期自动清理（2 在 t=6 过期，3 在 t=7 过期）
        now = now.AddMinutes(4);
        Assert.False(tracker.IsPending(2));
        Assert.True(tracker.IsPending(3));
        now = now.AddMinutes(1);
        Assert.False(tracker.IsPending(3));
        Assert.Equal(0, tracker.Count);
    }

    private static void AssertMessageOnly(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var props = doc.RootElement.EnumerateObject().ToList();
        Assert.Single(props);
        Assert.Equal("message", props[0].Name);
        Assert.False(string.IsNullOrWhiteSpace(props[0].Value.GetString()));
    }

    private sealed class FakeWorkUpdateService : IWorkUpdateService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Func<WorkUpdatedRequest, string, CancellationToken, Task<WorkUpdateOutcome>> Handler { get; init; } =
            (req, seq, _) => Task.FromResult(new WorkUpdateOutcome(
                HttpStatusCode.OK,
                new WorkUpdatedResponse
                {
                    Updated = true,
                    ThreadId = req.ThreadId,
                    AuthorId = req.AuthorId,
                    SequenceId = seq,
                    UpdateCount = 1,
                    UpdatedAt = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero),
                    UpdatedJumpUrl = "https://discord.com/channels/1/1001/2",
                }));

        public Task<WorkUpdateOutcome> RecordWorkUpdatedAsync(
            WorkUpdatedRequest request,
            string normalizedSequenceId,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Handler(request, normalizedSequenceId, cancellationToken);
        }
    }

    private sealed class RecordingHealthReporter : IDataCenterHealthReporter
    {
        public List<(string Category, IncidentSeverity Severity, string Title, string? Detail, string? DedupeKey)> Reported { get; } = [];
        public List<(string Category, string DedupeKey, string Title, string? Detail)> Resolved { get; } = [];

        public void RegisterScheduledJobs(LunariumScheduler scheduler, TimeSpan? defaultGracePeriod = null)
        {
        }

        public Task RunScheduledJobAsync(
            LunariumScheduler? scheduler,
            Func<HealthJobContext, Task> action,
            HealthJobOptions? options = null,
            string? fallbackJobId = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void ReportIncident(
            string category,
            IncidentSeverity severity,
            string title,
            string? detail = null,
            string? dedupeKey = null)
        {
            lock (Reported)
            {
                Reported.Add((category, severity, title, detail, dedupeKey));
            }
        }

        public void ResolveIncidentIfActive(
            string category,
            string dedupeKey,
            string title,
            string? detail = null)
        {
            lock (Resolved)
            {
                Resolved.Add((category, dedupeKey, title, detail));
            }
        }
    }

    private sealed class RpcHarness : IAsyncDisposable
    {
        private readonly string _tempDir;
        private readonly ILogger _logger;
        private readonly DataCenterRpcServer _server;

        public HttpClient Http { get; }

        private RpcHarness(string tempDir, ILogger logger, DataCenterRpcServer server, int port)
        {
            _tempDir = tempDir;
            _logger = logger;
            _server = server;
            Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        }

        public static RpcHarness Start(IWorkUpdateService service, IDataCenterHealthReporter? reporter = null)
        {
            var port = AllocateFreeLoopbackPort();
            var dir = Path.Combine(Path.GetTempPath(), $"dc-rpc-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);

            var tokenFile = Path.Combine(dir, "rpc.token");
            File.WriteAllText(tokenFile, Token);

            var cfgPath = Path.Combine(dir, "appsettings.json");
            var cfg = new DataCenterConfig
            {
                DeployerConfig = new DeployerConfig
                {
                    DeployerIds = [100000000000000001UL],
                    PrimaryMaintainerId = 100000000000000001UL,
                    LogChannelId = 100000000000000002UL,
                    BotTokenEnvVar = DataCenterConfig.DefaultBotTokenEnvVar,
                },
                RpcConfig = new RpcConfig
                {
                    Local = new LocalRpcServerConfig
                    {
                        Enabled = true,
                        Port = port,
                        AuthTokenFile = tokenFile,
                        AuthTokenEnvVar = DataCenterConfig.DefaultRpcAuthTokenEnvVar,
                    },
                },
                GuildConfigs = new Dictionary<ulong, DataCenterGuildConfig>
                {
                    [100000000000000010UL] = new()
                    {
                        AdminRoleIds = [100000000000000011UL],
                        EnableScan = true,
                        ValidChannels = new Dictionary<string, ulong>
                        {
                            ["作品区"] = 100000000000000020UL,
                        },
                    },
                },
            };
            File.WriteAllText(cfgPath, JsonSerializer.Serialize(cfg, JsonConfigOptions.Write));

            var logger = new LoggerBuilder().SetLoggerName($"DataCenterRpc-{Guid.NewGuid():N}").Build();
            var loader = new DataCenterConfigLoader(logger, cfgPath);
            var server = new DataCenterRpcServer(logger, loader, service, reporter);
            server.Start();

            return new RpcHarness(dir, logger, server, port);
        }

        public async Task<HttpResponseMessage> PostRawJsonAsync(string json, string? tokenHeader)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, DataCenterProtoRoutes.WorkUpdated)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            if (tokenHeader is not null)
            {
                request.Headers.Add(LocalHttpHeaders.AuthToken, tokenHeader);
            }

            return await Http.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _server.StopAsync();
            await _server.DisposeAsync();
            if (_logger is IAsyncDisposable ad)
            {
                await ad.DisposeAsync();
            }

            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
            }
        }

        private static int AllocateFreeLoopbackPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
