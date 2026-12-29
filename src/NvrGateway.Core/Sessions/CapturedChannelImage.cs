namespace NvrGateway.Core;

/// <summary>一次通道抓图的内存结果，仅在当前请求内使用。</summary>
public sealed record CapturedChannelImage(
    Guid InstanceId,
    string DeviceId,
    int ChannelNo,
    byte[] JpegBytes,
    DateTimeOffset CapturedAt);
