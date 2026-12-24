namespace NvrGateway.Contracts;

/// <summary>通过 HTTP 创建临时 NVR 长连接的请求。</summary>
/// <remarks>密码只用于当前进程，不会写入数据库或配置文件。</remarks>
public sealed class CreateConnectionRequest
{
    public string DeviceId { get; set; } = string.Empty;
    public NvrBrand Brand { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public ChannelPollingOptions? ChannelPolling { get; set; }
    public WebhookOptions? Webhook { get; set; }
}

/// <summary>不包含账号和密码的设备网络端点。</summary>
public sealed record ConnectionEndpoint(string Host, int Port);

/// <summary>当前进程中某个设备连接的完整状态。</summary>
public sealed record ConnectionStatusResponse(
    Guid InstanceId,
    string DeviceId,
    NvrBrand Brand,
    ConnectionEndpoint Endpoint,
    ConnectionState Status,
    DateTimeOffset StateChangedAt,
    DateTimeOffset? LastOnlineAt,
    int RetryCount,
    ConnectionError? LastError,
    ChannelPollingOptions ChannelPolling);

/// <summary>连接请求进入异步队列后的受理结果。</summary>
public sealed record CreateConnectionResponse(
    Guid InstanceId,
    string DeviceId,
    NvrBrand Brand,
    ConnectionState Status,
    DateTimeOffset AcceptedAt);
