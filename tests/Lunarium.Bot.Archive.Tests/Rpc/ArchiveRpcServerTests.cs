using System.Net;

using Lunarium.Bot.Archive.Archiver;
using Lunarium.Bot.Archive.Health;
using Lunarium.Bot.Archive.Model;
using Lunarium.Bot.Archive.Rpc;
using Lunarium.Bot.Archive.Tests.TestSupport;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Health;
using Lunarium.Bot.Framework.LocalHttp;
using Lunarium.Bot.Proto.Archive;
using Lunarium.Bot.Proto.Health;
using Lunarium.Logging;

namespace Lunarium.Bot.Archive.Tests.Rpc;

public sealed class ArchiveRpcServerTests
{
    private const string Token = "test-token";

    [Fact]
    public async Task Health_IsUnauthenticatedAndReturnsOk()
    {
        await using var harness = RpcHarness.Start(new FakeArchiveOperations(), clientToken: null);

        var result = await harness.Client.GetAsync(
            "/healthz",
            ArchiveHealthJson.Context.ArchiveHealthResponse);

        Assert.True(result.IsSuccess);
        Assert.Equal("ok", result.Body!.Status);
        Assert.True(result.Body.Timestamp > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task PriorityAdd_Success_MapsResponse()
    {
        var expireAt = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
        var operations = new FakeArchiveOperations
        {
            AddIsUpdated = true,
            AddEffectiveExpireAt = expireAt,
        };
        await using var harness = RpcHarness.Start(operations);

        var result = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            NewAddRequest("seq-add-ok"),
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        Assert.True(result.IsSuccess);
        Assert.True(result.Body!.IsUpdated);
        Assert.Equal(expireAt, result.Body.EffectiveExpireAt);
        Assert.Equal(1, operations.AddCalls);
    }

    [Fact]
    public async Task PriorityAdd_SameSequenceId_ExecutesOnce()
    {
        var operations = new FakeArchiveOperations();
        await using var harness = RpcHarness.Start(operations);
        var request = NewAddRequest("seq-add-idempotent");

        var first = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            request,
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        var second = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            request,
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal(1, operations.AddCalls);
        Assert.Equal(first.Body, second.Body);
    }

    [Fact]
    public async Task PriorityAdd_NonSuccess_IsNotCached()
    {
        var operations = new FakeArchiveOperations
        {
            AddStatus = HttpStatusCode.BadRequest,
            AddMessage = "原因不能为空",
        };
        await using var harness = RpcHarness.Start(operations);
        var request = NewAddRequest("seq-add-bad");

        var first = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            request,
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        var second = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            request,
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode!.Value);
        Assert.Equal("原因不能为空", first.ErrorMessage);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode!.Value);
        Assert.Equal(2, operations.AddCalls);
    }

    [Fact]
    public async Task PriorityAdd_MissingSequenceId_ReturnsBadRequestWithoutCallingOperations()
    {
        var operations = new FakeArchiveOperations();
        await using var harness = RpcHarness.Start(operations);
        var request = NewAddRequest("   ");

        var result = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            request,
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode!.Value);
        Assert.Contains("SequenceId", result.ErrorMessage);
        Assert.Equal(0, operations.AddCalls);
    }

    [Fact]
    public async Task PriorityAdd_OperationThrows_ReturnsInternalServerError()
    {
        var operations = new FakeArchiveOperations
        {
            AddException = new InvalidOperationException("boom"),
        };
        await using var harness = RpcHarness.Start(operations);

        var result = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            NewAddRequest("seq-add-throw"),
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        Assert.Equal(HttpStatusCode.InternalServerError, result.StatusCode!.Value);
        Assert.Equal("服务内部错误", result.ErrorMessage);
        Assert.Equal(1, operations.AddCalls);
    }

    [Fact]
    public async Task PriorityRemove_NotFound_MapsMessage()
    {
        var operations = new FakeArchiveOperations
        {
            RemoveStatus = HttpStatusCode.NotFound,
            RemoveMessage = "该帖子不在优先归档列表中",
        };
        await using var harness = RpcHarness.Start(operations);

        var result = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityRemove,
            new PriorityArchiveRemoveRequest
            {
                GuildId = 1,
                ThreadId = 2,
                OperatorId = 3,
                SequenceId = "seq-remove",
            },
            ArchiveProtoJson.Context.PriorityArchiveRemoveRequest,
            ArchiveProtoJson.Context.SimpleArchiveResponse);

        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode!.Value);
        Assert.Equal("该帖子不在优先归档列表中", result.ErrorMessage);
        Assert.Equal(1, operations.RemoveCalls);
    }

    [Fact]
    public async Task ThreadLock_Conflict_MapsMessage()
    {
        var operations = new FakeArchiveOperations
        {
            LockStatus = HttpStatusCode.Conflict,
            LockMessage = "该帖子处于置顶状态",
        };
        await using var harness = RpcHarness.Start(operations);

        var result = await harness.Client.PostAsync(
            ArchiveProtoRoutes.ThreadLock,
            new ThreadLockRequest
            {
                GuildId = 1,
                ThreadId = 2,
                OperatorId = 3,
                Reason = "锁帖",
                SequenceId = "seq-lock",
            },
            ArchiveProtoJson.Context.ThreadLockRequest,
            ArchiveProtoJson.Context.ThreadLockResponse);

        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode!.Value);
        Assert.Equal("该帖子处于置顶状态", result.ErrorMessage);
        Assert.Equal(1, operations.LockCalls);
    }

    [Fact]
    public async Task ThreadLock_PermanentLock_ReturnsNullEffectiveExpireAt()
    {
        var operations = new FakeArchiveOperations
        {
            LockIsUpdated = true,
            LockEffectiveExpireAt = null,
        };
        await using var harness = RpcHarness.Start(operations);

        var result = await harness.Client.PostAsync(
            ArchiveProtoRoutes.ThreadLock,
            new ThreadLockRequest
            {
                GuildId = 1,
                ThreadId = 2,
                OperatorId = 3,
                Reason = "永久锁帖",
                SequenceId = "seq-lock-permanent",
            },
            ArchiveProtoJson.Context.ThreadLockRequest,
            ArchiveProtoJson.Context.ThreadLockResponse);

        Assert.True(result.IsSuccess);
        Assert.True(result.Body!.IsUpdated);
        Assert.Null(result.Body.EffectiveExpireAt);
        Assert.Equal(1, operations.LockCalls);
    }

    [Fact]
    public async Task ThreadUnlock_Forbidden_MapsMessage()
    {
        var operations = new FakeArchiveOperations
        {
            UnlockStatus = HttpStatusCode.Forbidden,
            UnlockMessage = "Bot 无权操作该帖子",
        };
        await using var harness = RpcHarness.Start(operations);

        var result = await harness.Client.PostAsync(
            ArchiveProtoRoutes.ThreadUnlock,
            new ThreadUnlockRequest
            {
                GuildId = 1,
                ThreadId = 2,
                OperatorId = 3,
                KeepArchived = true,
                SequenceId = "seq-unlock",
            },
            ArchiveProtoJson.Context.ThreadUnlockRequest,
            ArchiveProtoJson.Context.ThreadUnlockResponse);

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode!.Value);
        Assert.Equal("Bot 无权操作该帖子", result.ErrorMessage);
        Assert.Equal(1, operations.UnlockCalls);
    }

    [Fact]
    public async Task WrongToken_ReturnsUnauthorizedWithoutCallingOperations()
    {
        var operations = new FakeArchiveOperations();
        await using var harness = RpcHarness.Start(operations, clientToken: "wrong-token");

        var result = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            NewAddRequest("seq-auth"),
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);

        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode!.Value);
        Assert.Equal(0, operations.AddCalls);
    }

    private static PriorityArchiveAddRequest NewAddRequest(string sequenceId)
    {
        return new PriorityArchiveAddRequest
        {
            GuildId = 1,
            ThreadId = 2,
            OperatorId = 3,
            Reason = "测试原因",
            SequenceId = sequenceId,
        };
    }

    private sealed class RpcHarness : IAsyncDisposable
    {
        private readonly TempDirectory _temp;
        private readonly EnvironmentVariableScope _environment;
        private readonly LocalHttpClient _client;
        private readonly ArchiveRpcServer _server;

        private RpcHarness(
            TempDirectory temp,
            EnvironmentVariableScope environment,
            ArchiveRpcServer server,
            LocalHttpClient client)
        {
            _temp = temp;
            _environment = environment;
            _server = server;
            _client = client;
        }

        public LocalHttpClient Client => _client;

        public static RpcHarness Start(
            FakeArchiveOperations operations,
            string? clientToken = Token,
            string? serverToken = Token,
            string? serverTokenFileContent = null,
            IArchiveHealthReporter? healthReporter = null)
        {
            var temp = new TempDirectory();
            EnvironmentVariableScope? environment = null;

            try
            {
                var port = TestPorts.GetFreeLoopbackPort();
                string? tokenFilePath = serverTokenFileContent is null
                    ? null
                    : temp.WriteFile("rpc.token", serverTokenFileContent);
                var configPath = temp.WriteFile("appsettings.json", BuildConfig(port, tokenFilePath));
                var logger = TestLoggers.Create();

                environment = new EnvironmentVariableScope("ARCHIVE_RPC_TOKEN", serverToken);

                var configLoader = new ConfigLoader<ArchiveConfig>(logger, configPath);
                var server = new ArchiveRpcServer(logger, configLoader, operations, healthReporter);
                server.Start();

                var client = new LocalHttpClient(
                    logger,
                    new LocalHttpClientOptions
                    {
                        BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                        AuthToken = clientToken,
                    });

                return new RpcHarness(temp, environment, server, client);
            }
            catch
            {
                environment?.Dispose();
                temp.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _server.DisposeAsync();
            _environment.Dispose();
            _temp.Dispose();
        }

        private static string BuildConfig(int port, string? tokenFilePath)
        {
            var authTokenFileJson = tokenFilePath is null
                ? "null"
                : System.Text.Json.JsonSerializer.Serialize(tokenFilePath);

            return $$"""
                {
                  "DeployerConfig": {
                    "DeployerIds": [1],
                    "PrimaryMaintainerId": 1,
                    "LogChannelId": 1,
                    "AllowModifyByInteraction": false
                  },
                  "HealthConfig": {
                    "Enabled": false,
                    "Host": "127.0.0.1",
                    "Port": 52000
                  },
                  "RpcConfig": {
                    "Local": {
                      "Enabled": true,
                      "Host": "127.0.0.1",
                      "Port": {{port}},
                      "AuthTokenFile": {{authTokenFileJson}},
                      "AuthTokenEnvVar": "ARCHIVE_RPC_TOKEN"
                    },
                    "Remote": {}
                  },
                  "GuildConfigs": {
                    "100": {
                      "ArchiveLimit": 970,
                      "PinnedMonitoringChannelIds": [],
                      "StaffChannelId": 0,
                      "StaffRoleIds": []
                    }
                  },
                  "IntervalMin": 10
                }
                """;
        }
    }

    [Fact]
    public async Task RpcIncidents_ReportedOnlyFor500Errors_AndNotFor400_404_409()
    {
        var reporter = new RecordingHealthReporter();
        var operations = new FakeArchiveOperations();
        await using var harness = RpcHarness.Start(operations, healthReporter: reporter);

        // 400 (非法 SequenceId)
        var badReq = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            NewAddRequest("   "),
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);
        Assert.Equal(HttpStatusCode.BadRequest, badReq.StatusCode);

        // 404
        operations.RemoveStatus = HttpStatusCode.NotFound;
        operations.RemoveMessage = "not found";
        var notFound = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityRemove,
            new PriorityArchiveRemoveRequest { SequenceId = "seq-404", GuildId = 1, ThreadId = 2, OperatorId = 3 },
            ArchiveProtoJson.Context.PriorityArchiveRemoveRequest,
            ArchiveProtoJson.Context.SimpleArchiveResponse);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        // 409
        operations.LockStatus = HttpStatusCode.Conflict;
        operations.LockMessage = "pinned";
        var conflict = await harness.Client.PostAsync(
            ArchiveProtoRoutes.ThreadLock,
            new ThreadLockRequest { SequenceId = "seq-409", GuildId = 1, ThreadId = 2, OperatorId = 3, Reason = "test" },
            ArchiveProtoJson.Context.ThreadLockRequest,
            ArchiveProtoJson.Context.ThreadLockResponse);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        Assert.Empty(reporter.Incidents);

        // 500（操作服务返回 InternalServerError）
        operations.UnlockStatus = HttpStatusCode.InternalServerError;
        operations.UnlockMessage = "internal boom";
        var status500 = await harness.Client.PostAsync(
            ArchiveProtoRoutes.ThreadUnlock,
            new ThreadUnlockRequest { SequenceId = "seq-500-status", GuildId = 1, ThreadId = 2, OperatorId = 3 },
            ArchiveProtoJson.Context.ThreadUnlockRequest,
            ArchiveProtoJson.Context.ThreadUnlockResponse);
        Assert.Equal(HttpStatusCode.InternalServerError, status500.StatusCode);

        // 500（未捕获异常）
        operations.AddException = new InvalidOperationException("unexpected crash");
        var exception500 = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityAdd,
            NewAddRequest("seq-500-ex"),
            ArchiveProtoJson.Context.PriorityArchiveAddRequest,
            ArchiveProtoJson.Context.PriorityArchiveAddResponse);
        Assert.Equal(HttpStatusCode.InternalServerError, exception500.StatusCode);

        Assert.Equal(2, reporter.Incidents.Count);
        Assert.Equal("Rpc", reporter.Incidents[0].Category);
        Assert.Equal(IncidentSeverity.Error, reporter.Incidents[0].Severity);
        Assert.Equal($"rpc-error:{ArchiveProtoRoutes.ThreadUnlock}", reporter.Incidents[0].DedupeKey);

        Assert.Equal("Rpc", reporter.Incidents[1].Category);
        Assert.Equal(IncidentSeverity.Error, reporter.Incidents[1].Severity);
        Assert.Equal($"rpc-error:{ArchiveProtoRoutes.PriorityAdd}", reporter.Incidents[1].DedupeKey);
        Assert.Contains("unexpected crash", reporter.Incidents[1].Detail);
    }

    private sealed class RecordingHealthReporter : IArchiveHealthReporter
    {
        public List<(string Category, IncidentSeverity Severity, string Title, string? Detail, string? DedupeKey)> Incidents { get; } = [];

        public void RegisterJobs(IEnumerable<JobRegistrationSpec> jobs)
        {
        }

        public Task RunJobAsync(
            string jobId,
            Func<HealthJobContext, Task> action,
            HealthJobOptions? options = null,
            CancellationToken cancellationToken = default)
            => action(new HealthJobContext(jobId, string.Empty, DateTimeOffset.UtcNow));

        public void ReportIncident(string category, IncidentSeverity severity, string title, string? detail = null, string? dedupeKey = null)
            => Incidents.Add((category, severity, title, detail, dedupeKey));

        public void ResolveIncidentIfActive(string category, string dedupeKey, string title, string? detail = null)
        {
        }
    }

    [Fact]
    public async Task AuthTokenFile_TakesPrecedenceOverEnvVar()
    {
        var operations = new FakeArchiveOperations();
        await using var harness = RpcHarness.Start(
            operations,
            clientToken: "file-token-priority",
            serverToken: "env-token-should-be-ignored",
            serverTokenFileContent: "  file-token-priority\n");

        var response = await harness.Client.PostAsync(
            ArchiveProtoRoutes.PriorityRemove,
            new PriorityArchiveRemoveRequest
            {
                SequenceId = "seq-file-token-1",
                GuildId = 100,
                ThreadId = 999,
                OperatorId = 1,
            },
            ArchiveProtoJson.Context.PriorityArchiveRemoveRequest,
            ArchiveProtoJson.Context.SimpleArchiveResponse);

        Assert.True(response.TransportSucceeded);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
