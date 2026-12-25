using Lunarium.Bot.HealthMonitor.Probing;
using Lunarium.Bot.HealthMonitor.Tests.TestSupport;
using Lunarium.Bot.Proto.Health;

namespace Lunarium.Bot.HealthMonitor.Tests;

public sealed class SystemdProbeTests
{
    private sealed class FakeCommandRunner : ICommandRunner
    {
        public List<(string FileName, IReadOnlyList<string> Args)> Calls { get; } = [];
        public Func<string, IReadOnlyList<string>, CommandExecutionResult>? Handler { get; set; }

        public Task<CommandExecutionResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Calls.Add((fileName, arguments));
            var result = Handler is not null
                ? Handler(fileName, arguments)
                : new CommandExecutionResult(false, false, -1, string.Empty, "not configured");
            return Task.FromResult(result);
        }
    }

    [Theory]
    [InlineData("lunariumbot-ticket.service", true)]
    [InlineData("lunarium.bot_archive@1.service", true)]
    [InlineData("user@1000.service", false)]
    [InlineData("bad unit.service", false)]
    [InlineData("evil.service;rm -rf /", false)]
    [InlineData("../evil.service", false)]
    [InlineData("foo.scope", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidUnitName_EnforcesWhitelist(string? unit, bool expected)
    {
        Assert.Equal(expected, SystemdProbe.IsValidUnitName(unit));
    }

    [Fact]
    public async Task InspectDetail_RejectsInjectedUnitWithoutSpawningProcess()
    {
        var runner = new FakeCommandRunner();
        var liveness = new FakeLivenessChecker();
        var probe = new SystemdProbe(TestLoggers.Create(), runner, liveness);

        var detail = await probe.InspectDetailAsync("foo.service; whoami", 1234, "Lunarium.Bot.Ticket", CancellationToken.None);

        Assert.False(detail.IsSystemdManaged);
        Assert.Empty(runner.Calls);
        Assert.Contains("白名单", detail.Diagnosis.Summary);
    }

    [Fact]
    public void ParseSystemctlShow_HandlesNotSetValues()
    {
        const string output = """
            ActiveState=inactive
            SubState=dead
            Result=success
            ExecMainPID=0
            ExecMainStatus=0
            ExecMainCode=1
            NRestarts=2
            ActiveEnterTimestamp=
            MemoryCurrent=[not set]
            """;

        var status = SystemdProbe.ParseSystemctlShow("lunariumbot-ticket.service", output);
        Assert.Equal("lunariumbot-ticket.service", status.UnitName);
        Assert.Equal("inactive", status.ActiveState);
        Assert.Equal("dead", status.SubState);
        Assert.Equal("success", status.Result);
        Assert.Equal(2, status.NRestarts);
        Assert.Null(status.ActiveEnterTimestamp);
        Assert.Null(status.MemoryCurrentBytes);
    }

    [Theory]
    [InlineData("failed", "failed", "oom-kill", 1, false, IncidentSeverity.Critical, "OOM")]
    [InlineData("activating", "auto-restart", "exit-code", 5, false, IncidentSeverity.Critical, "重启循环")]
    [InlineData("inactive", "dead", "success", 0, true, IncidentSeverity.Info, "正常停服")]
    [InlineData("active", "running", "success", 0, false, IncidentSeverity.Critical, "假死")]
    [InlineData("deactivating", "stop-sigterm", "timeout", 0, false, IncidentSeverity.Error, "状态异常")]
    public void DiagnoseUnit_ClassifiesRootCauses(
        string active,
        string sub,
        string result,
        int restarts,
        bool expectedGraceful,
        IncidentSeverity expectedSeverity,
        string expectedKeyword)
    {
        var status = new SystemdUnitStatus(
            "lunariumbot-ticket.service",
            active,
            sub,
            result,
            4242,
            1,
            1,
            restarts,
            null,
            128 * 1024 * 1024);

        var diagnosis = SystemdProbe.DiagnoseUnit(status, "log line");

        Assert.Equal(expectedGraceful, diagnosis.IsGracefulOperatorStop);
        Assert.Equal(expectedSeverity, diagnosis.RecommendedSeverity);
        Assert.Contains(expectedKeyword, diagnosis.Summary);
        Assert.Equal("log line", diagnosis.RecentLogs);
    }

    [Fact]
    public async Task InspectDetail_UsesUserScopeAndTruncatesLogs()
    {
        var runner = new FakeCommandRunner();
        var longLogs = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"2026-12-25T02:00:{i:D2}Z host app: line-{i} " + new string('x', 120)));
        runner.Handler = (file, _) => file == "systemctl"
            ? new CommandExecutionResult(true, false, 0, "ActiveState=active\nSubState=running\nResult=success\nExecMainPID=500\nNRestarts=0\n", string.Empty)
            : new CommandExecutionResult(true, false, 0, longLogs, string.Empty);

        var probe = new SystemdProbe(TestLoggers.Create(), runner, new FakeLivenessChecker());
        var detail = await probe.InspectDetailAsync("lunariumbot-ticket.service", 500, "Lunarium.Bot.Ticket", CancellationToken.None);

        Assert.True(detail.IsSystemdManaged);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal("systemctl", runner.Calls[0].FileName);
        Assert.Contains("--user", runner.Calls[0].Args);
        Assert.Equal("journalctl", runner.Calls[1].FileName);
        Assert.Contains("--user", runner.Calls[1].Args);

        Assert.NotNull(detail.RecentLogs);
        Assert.True(detail.RecentLogs.Length <= SystemdProbe.MaxLogChars);
        Assert.Contains("line-30", detail.RecentLogs);
        Assert.DoesNotContain("line-1 ", detail.RecentLogs);
    }

    [Fact]
    public async Task InspectDetail_DegradesWhenSystemdMissingOrTimedOutOrUnmanaged()
    {
        var liveness = new FakeLivenessChecker();
        liveness.AliveProcesses.Add((9001, "MyBot"));

        // 无 unit 且进程存活
        var unmanagedProbe = new SystemdProbe(TestLoggers.Create(), new FakeCommandRunner(), liveness);
        var aliveDetail = await unmanagedProbe.InspectDetailAsync(null, 9001, "MyBot", CancellationToken.None);
        Assert.False(aliveDetail.IsSystemdManaged);
        Assert.Contains("仍存活", aliveDetail.Diagnosis.Summary);

        // 无 unit 且进程已退出
        var deadDetail = await unmanagedProbe.InspectDetailAsync(null, 9002, "MyBot", CancellationToken.None);
        Assert.False(deadDetail.IsSystemdManaged);
        Assert.Contains("已退出", deadDetail.Diagnosis.Summary);

        // systemctl 超时降级
        var timeoutRunner = new FakeCommandRunner
        {
            Handler = (_, _) => new CommandExecutionResult(true, true, -1, string.Empty, "timeout"),
        };
        var timeoutProbe = new SystemdProbe(TestLoggers.Create(), timeoutRunner, liveness);
        var timeoutDetail = await timeoutProbe.InspectDetailAsync("lunariumbot-ticket.service", 9001, "MyBot", CancellationToken.None);
        Assert.False(timeoutDetail.IsSystemdManaged);
        Assert.Contains("超时", timeoutDetail.Diagnosis.Summary);
    }

    [Fact]
    public void ParseUnitFromCgroup_AndTruncateLogs_WorkAsExpected()
    {
        Assert.Equal(
            "lunariumbot-archive.service",
            SystemdProbe.ParseUnitFromCgroup("0::/user.slice/user-1000.slice/user@1000.service/app.slice/lunariumbot-archive.service\n"));
        Assert.Null(SystemdProbe.ParseUnitFromCgroup("0::/user.slice/user-1000.slice/user@1000.service\n"));

        var twentyLines = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"L{i}"));
        var truncated = SystemdProbe.TruncateLogs(twentyLines, maxLines: 15, maxChars: 1800);
        Assert.NotNull(truncated);
        Assert.Equal(15, truncated.Split('\n').Length);
        Assert.StartsWith("L6", truncated);
        Assert.EndsWith("L20", truncated);
    }
}
