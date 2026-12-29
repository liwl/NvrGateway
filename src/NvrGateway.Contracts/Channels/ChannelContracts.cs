namespace NvrGateway.Contracts;

/// <summary>设备级通道轮询设置；默认不启用。</summary>
public sealed class ChannelPollingOptions
{
    public bool Enabled { get; set; }
    public int IntervalSeconds { get; set; } = 60;
    public int StaleAfterSeconds { get; set; } = 120;
}

/// <summary>运行期修改某台设备通道轮询设置的请求。</summary>
public sealed class UpdateChannelPollingRequest
{
    public bool Enabled { get; set; }
    public int IntervalSeconds { get; set; } = 60;
    public int StaleAfterSeconds { get; set; } = 120;
}

/// <summary>厂商 SDK 返回并转换后的单个通道状态。</summary>
public sealed record NvrChannelStatus(
    int ChannelNo,
    string? Name,
    bool? Online,
    SignalStatus SignalStatus,
    string? VendorStatus,
    DateTimeOffset ObservedAt);

/// <summary>某台设备最近一次通道状态快照。</summary>
public sealed record ChannelSnapshotResponse(
    Guid InstanceId,
    string DeviceId,
    ChannelRefreshStatus RefreshStatus,
    DateTimeOffset? LastRefreshedAt,
    bool IsStale,
    int ChannelCount,
    IReadOnlyList<NvrChannelStatus> Channels,
    ConnectionError? LastError);

/// <summary>通道抓图的 JSON 结果；默认接口直接返回 JPEG 二进制。</summary>
public sealed record ChannelSnapshotImageResponse(
    Guid InstanceId,
    string DeviceId,
    int ChannelNo,
    string ContentType,
    DateTimeOffset CapturedAt,
    int ByteLength,
    string ImageBase64);
