namespace NvrGateway.Core;

/// <summary>兼容接口设备写命令的进程内并发闸门；满额时立即拒绝，不无限排队。</summary>
public sealed class DeviceWriteLimiter : IDisposable
{
    private readonly SemaphoreSlim _semaphore;

    public DeviceWriteLimiter(GatewayOptions options)
    {
        var limit = Math.Max(1, options.WriteOperationConcurrency);
        _semaphore = new SemaphoreSlim(limit, limit);
    }

    /// <summary>尝试获取一个写操作名额；不等待。</summary>
    public bool TryEnter() => _semaphore.Wait(0);

    public void Exit() => _semaphore.Release();

    public void Dispose() => _semaphore.Dispose();
}
