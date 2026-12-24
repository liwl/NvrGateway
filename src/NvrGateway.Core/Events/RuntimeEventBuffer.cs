using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 有界的进程内事件环形缓冲。容量满时淘汰最早事件，不进行磁盘持久化。
/// </summary>
public sealed class RuntimeEventBuffer
{
    private readonly object _sync = new();
    private readonly Queue<RuntimeEvent> _events;
    private readonly int _capacity;
    private readonly RuntimeIdentity _identity;
    private long _sequence;

    public RuntimeEventBuffer(
        GatewayOptions options,
        RuntimeIdentity identity)
    {
        _capacity = Math.Max(1, options.EventCapacity);
        _events = new Queue<RuntimeEvent>(Math.Min(_capacity, 1024));
        _identity = identity;
    }

    public RuntimeEvent Append(
        string deviceId,
        NvrBrand brand,
        RuntimeEventType type,
        string? reason = null,
        string? vendorCode = null)
    {
        lock (_sync)
        {
            var runtimeEvent = new RuntimeEvent(
                Guid.NewGuid().ToString("N"),
                ++_sequence,
                _identity.InstanceId,
                deviceId,
                brand,
                type,
                DateTimeOffset.UtcNow,
                reason,
                vendorCode);

            if (_events.Count == _capacity)
            {
                _events.Dequeue();
            }

            _events.Enqueue(runtimeEvent);
            return runtimeEvent;
        }
    }

    public EventsResponse Query(
        string? deviceId,
        RuntimeEventType? type,
        long afterSequence,
        int limit)
    {
        lock (_sync)
        {
            var safeLimit = Math.Clamp(limit, 1, 1000);
            var selected = _events
                .Where(item => item.Sequence > afterSequence)
                .Where(item => deviceId is null || item.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase))
                .Where(item => type is null || item.Type == type)
                .Take(safeLimit)
                .ToArray();

            var oldest = _events.Count == 0 ? 0 : _events.Peek().Sequence;
            return new EventsResponse(
                _identity.InstanceId,
                oldest,
                _sequence,
                selected);
        }
    }
}
