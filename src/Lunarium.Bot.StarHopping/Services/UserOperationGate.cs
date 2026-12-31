using System.Collections.Concurrent;

namespace Lunarium.Bot.StarHopping.Services;

/// <summary>
/// 按用户 ID 串行化领取身份组、黑名单写入与身份组回收等操作，
/// 避免「检查黑名单 → 发放身份组」与「写入黑名单 → 移除身份组」交错产生竞态。
/// </summary>
public sealed class UserOperationGate
{
    private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _gates = new();

    /// <summary>获取指定用户的异步互斥锁（配合 <c>using</c> 自动释放）。</summary>
    public async Task<IDisposable> AcquireAsync(ulong userId, CancellationToken cancellationToken = default)
    {
        var gate = _gates.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
