using System.Net;

using Lunarium.Bot.Framework.LocalHttp;

namespace Lunarium.Bot.Framework.Tests.LocalHttp;

public sealed class IdempotencyGateTests
{
    [Fact]
    public async Task SameKey_ExecutesActionOnlyOnce()
    {
        var gate = new IdempotencyGate<string>();
        var started = NewTcs();
        var release = NewTcs();
        var calls = 0;

        async Task<RpcResult<string>> Action(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult(true);
            await release.Task;
            return RpcResult<string>.Ok("ok");
        }

        var first = gate.ExecuteAsync("key", Action, CancellationToken.None);
        await started.Task;

        var second = gate.ExecuteAsync("key", Action, CancellationToken.None);
        release.TrySetResult(true);

        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, calls);
        Assert.All(results, result => Assert.Equal("ok", result.Body));
    }

    [Fact]
    public async Task SuccessResult_IsCachedWithinTtl()
    {
        var gate = new IdempotencyGate<string>();
        var calls = 0;

        Task<RpcResult<string>> Action(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(RpcResult<string>.Ok("ok"));
        }

        var first = await gate.ExecuteAsync("key", Action, CancellationToken.None);
        var second = await gate.ExecuteAsync("key", Action, CancellationToken.None);

        Assert.Equal("ok", first.Body);
        Assert.Equal("ok", second.Body);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task NonSuccessResult_IsNotCached()
    {
        var gate = new IdempotencyGate<string>();
        var calls = 0;

        Task<RpcResult<string>> Action(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(RpcResult<string>.Status(HttpStatusCode.BadRequest, "bad"));
        }

        await gate.ExecuteAsync("key", Action, CancellationToken.None);
        await gate.ExecuteAsync("key", Action, CancellationToken.None);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Exception_IsNotCached()
    {
        var gate = new IdempotencyGate<string>();
        var calls = 0;

        Task<RpcResult<string>> FailingAction(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("boom");
        }

        Task<RpcResult<string>> SuccessAction(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(RpcResult<string>.Ok("ok"));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => gate.ExecuteAsync("key", FailingAction, CancellationToken.None));

        var result = await gate.ExecuteAsync("key", SuccessAction, CancellationToken.None);

        Assert.Equal("ok", result.Body);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CallerCancellation_DoesNotCancelSharedExecution()
    {
        var gate = new IdempotencyGate<string>();
        var started = NewTcs();
        var release = NewTcs();
        var calls = 0;

        async Task<RpcResult<string>> Action(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult(true);
            await release.Task;
            return RpcResult<string>.Ok("ok");
        }

        using var cts = new CancellationTokenSource();
        var first = gate.ExecuteAsync("key", Action, cts.Token);
        await started.Task;

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var second = gate.ExecuteAsync("key", Action, CancellationToken.None);
        release.TrySetResult(true);

        var result = await second;

        Assert.Equal("ok", result.Body);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExpiredSuccessResult_IsExecutedAgain()
    {
        var gate = new IdempotencyGate<string>(ttl: TimeSpan.FromMilliseconds(50));
        var calls = 0;

        Task<RpcResult<string>> Action(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(RpcResult<string>.Ok("ok"));
        }

        await gate.ExecuteAsync("key", Action, CancellationToken.None);
        await Task.Delay(100);
        await gate.ExecuteAsync("key", Action, CancellationToken.None);

        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task BlankKey_Throws(string key)
    {
        var gate = new IdempotencyGate<string>();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            gate.ExecuteAsync(
                key,
                _ => Task.FromResult(RpcResult<string>.Ok("ok")),
                CancellationToken.None));
    }

    private static TaskCompletionSource<bool> NewTcs()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
