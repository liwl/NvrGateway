using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 单台 NVR 在当前进程中的可变运行状态。该类型不对 HTTP 层公开。
/// </summary>
internal sealed class RuntimeSession : IDisposable
{
    public RuntimeSession(
        CreateConnectionRequest request,
        ProtectedSecret password,
        ChannelPollingOptions polling,
        WebhookOptions? webhook)
    {
        DeviceId = request.DeviceId;
        Brand = request.Brand;
        Host = request.Host;
        Port = request.Port;
        Username = request.Username;
        Password = password;
        Polling = polling;
        Webhook = webhook;
        StateChangedAt = DateTimeOffset.UtcNow;
        NextPollingAt = DateTimeOffset.MaxValue;
        NextHealthCheckAt = DateTimeOffset.UtcNow;
    }

    // Sync 只保护快速的内存状态读写；任何 SDK 或 HTTP 调用都不能在该锁内执行。
    public object Sync { get; } = new();

    // 同一设备的登录、探测、通道刷新和注销必须串行，避免原生登录句柄并发释放。
    public SemaphoreSlim OperationGate { get; } = new(1, 1);

    public string DeviceId { get; }
    public NvrBrand Brand { get; }
    public string Host { get; }
    public int Port { get; }
    public string Username { get; }
    public ProtectedSecret Password { get; }
    public WebhookOptions? Webhook { get; }
    public ChannelPollingOptions Polling { get; set; }
    public ConnectionState State { get; set; } = ConnectionState.Accepted;
    public DateTimeOffset StateChangedAt { get; set; }
    public DateTimeOffset? LastOnlineAt { get; set; }
    public ConnectionError? LastError { get; set; }
    public int RetryCount { get; set; }
    public int ConsecutiveHealthFailures { get; set; }
    public DateTimeOffset? NextReconnectAt { get; set; }
    public DateTimeOffset NextPollingAt { get; set; }
    public DateTimeOffset NextHealthCheckAt { get; set; }
    public string? AdapterSessionToken { get; set; }
    public bool HasEverBeenOnline { get; set; }
    public bool Removed { get; set; }

    // 0/1 标志用于合并同一设备的重复连接命令，防止重连风暴塞满队列。
    public int CommandQueued;

    public ChannelRefreshStatus RefreshStatus { get; set; } = ChannelRefreshStatus.NeverRefreshed;
    public DateTimeOffset? LastRefreshedAt { get; set; }
    public IReadOnlyList<NvrChannelStatus> Channels { get; set; } = Array.Empty<NvrChannelStatus>();
    public ConnectionError? LastRefreshError { get; set; }

    public void Dispose() => Password.Dispose();
}
