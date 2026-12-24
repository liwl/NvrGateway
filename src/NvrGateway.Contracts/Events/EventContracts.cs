namespace NvrGateway.Contracts;

/// <summary>设备事件 Webhook 的目标、签名密钥和类型过滤条件。</summary>
public sealed class WebhookOptions
{
    public string Url { get; set; } = string.Empty;
    public string? Secret { get; set; }
    public List<RuntimeEventType>? EventTypes { get; set; }
}

/// <summary>仅保存在当前进程内存中的设备运行事件。</summary>
public sealed record RuntimeEvent(
    string EventId,
    long Sequence,
    Guid InstanceId,
    string DeviceId,
    NvrBrand Brand,
    RuntimeEventType Type,
    DateTimeOffset OccurredAt,
    string? Reason,
    string? VendorCode);

/// <summary>按序列号增量查询事件的响应。</summary>
public sealed record EventsResponse(
    Guid InstanceId,
    long OldestAvailableSequence,
    long LatestSequence,
    IReadOnlyList<RuntimeEvent> Events);
