namespace NvrGateway.Contracts;

/// <summary>网关支持的 NVR 厂商品牌。</summary>

public enum NvrBrand
{
    Hikvision,
    Dahua,
    Uniview
}

/// <summary>设备长连接在当前进程中的生命周期状态。</summary>
public enum ConnectionState
{
    Accepted,
    Connecting,
    Online,
    Offline,
    Reconnecting,
    AuthenticationFailed,
    Faulted,
    Disconnecting
}

/// <summary>通道当前的视频信号状态。</summary>
public enum SignalStatus
{
    Unknown,
    Normal,
    Offline,
    NoVideo,
    VideoLoss,
    Disabled
}

/// <summary>最近一次通道快照刷新的结果。</summary>
public enum ChannelRefreshStatus
{
    NeverRefreshed,
    Success,
    Failed
}

/// <summary>可查询及可推送的运行时事件类型。</summary>
public enum RuntimeEventType
{
    ConnectionAccepted,
    DeviceOnline,
    DeviceDisconnected,
    DeviceRecovered,
    AuthenticationFailed,
    ConnectionFailed,
    DeviceRemoved
}
