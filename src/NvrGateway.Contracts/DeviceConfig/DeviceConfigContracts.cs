namespace NvrGateway.Contracts;

/// <summary>修改指定通道名称的请求；名称去除首尾空白后不得为空。</summary>
public sealed class UpdateChannelNameRequest
{
    public string Name { get; set; } = string.Empty;
}

/// <summary>通道名称写入并回读校验成功后的结果。</summary>
public sealed record ChannelNameResponse(
    Guid InstanceId,
    string DeviceId,
    int ChannelNo,
    string Name,
    DateTimeOffset UpdatedAt);

/// <summary>设备校时结果；时间均为设备本地时间，SkewSeconds 为校时前设备时间与网关 UTC 的差值。</summary>
public sealed record TimeAdjustResponse(
    Guid InstanceId,
    string DeviceId,
    DateTimeOffset GatewayUtcNow,
    DateTimeOffset? DeviceTimeBefore,
    DateTimeOffset? WriteTarget,
    DateTimeOffset? DeviceTimeAfter,
    double? SkewSeconds,
    DateTimeOffset AdjustedAt);

/// <summary>配置通道录像计划的请求：整周完整替换，关闭录像时忽略 Days。</summary>
public sealed class UpdateRecordScheduleRequest
{
    public bool RecordEnabled { get; set; }
    public List<RecordScheduleDayConfig?>? Days { get; set; }
}

/// <summary>单日录像计划配置；AllDay 为 true 时使用全天录像并忽略 Segments。</summary>
public sealed class RecordScheduleDayConfig
{
    public bool AllDay { get; set; }
    public List<RecordScheduleSegmentConfig?>? Segments { get; set; }
}

/// <summary>录像时间段配置，Start/End 格式为 HH:MM，End 允许 24:00。</summary>
public sealed class RecordScheduleSegmentConfig
{
    public string Start { get; set; } = string.Empty;
    public string End { get; set; } = string.Empty;
}

/// <summary>通道录像计划写入并回读校验成功后的规范化整周计划。</summary>
public sealed record RecordScheduleResponse(
    Guid InstanceId,
    string DeviceId,
    int ChannelNo,
    bool RecordEnabled,
    IReadOnlyList<RecordScheduleDayResponse> Days,
    DateTimeOffset UpdatedAt);

/// <summary>单日录像计划响应；Days 固定 7 项，下标 0 为周日。</summary>
public sealed record RecordScheduleDayResponse(
    bool AllDay,
    IReadOnlyList<RecordScheduleSegmentResponse> Segments);

/// <summary>录像时间段响应，时间格式为 HH:MM，结束时间可能为 24:00。</summary>
public sealed record RecordScheduleSegmentResponse(string Start, string End);
