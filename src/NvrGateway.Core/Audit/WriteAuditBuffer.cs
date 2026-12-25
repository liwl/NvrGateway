using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>写操作审计记录的有界内存环形缓冲区；服务重启后清空。</summary>
public sealed class WriteAuditBuffer
{
    private readonly object _sync = new();
    private readonly Queue<DeviceWriteAuditRecord> _records;
    private readonly int _capacity;
    private readonly RuntimeIdentity _identity;
    private long _sequence;

    public WriteAuditBuffer(
        GatewayOptions options,
        RuntimeIdentity identity)
    {
        _capacity = Math.Max(1, options.AuditCapacity);
        _records = new Queue<DeviceWriteAuditRecord>(Math.Min(_capacity, 1024));
        _identity = identity;
    }

    public DeviceWriteAuditRecord Append(
        string traceId,
        string clientAddress,
        string cmdType,
        int devType,
        string devIp,
        int devPort,
        int? channelNo,
        string actor,
        string actionSummary,
        int errorId,
        string errorMsg,
        string? vendorCode,
        int httpStatus,
        long durationMs)
    {
        lock (_sync)
        {
            var record = new DeviceWriteAuditRecord(
                Guid.NewGuid().ToString("N"),
                ++_sequence,
                _identity.InstanceId,
                DateTimeOffset.UtcNow,
                traceId,
                clientAddress,
                cmdType,
                devType,
                devIp,
                devPort,
                channelNo,
                actor,
                actionSummary,
                errorId,
                errorMsg,
                vendorCode,
                httpStatus,
                Math.Max(0, durationMs));

            if (_records.Count == _capacity)
            {
                _records.Dequeue();
            }

            _records.Enqueue(record);
            return record;
        }
    }

    public DeviceWriteAuditQueryResponse Query(
        DateTimeOffset? from,
        DateTimeOffset? to,
        string? cmdType,
        string? devIp,
        int? devType,
        int? devPort,
        int page,
        int pageSize)
    {
        lock (_sync)
        {
            var safePage = Math.Max(1, page);
            var safePageSize = Math.Clamp(pageSize, 1, 200);

            IEnumerable<DeviceWriteAuditRecord> filtered = _records.Reverse();
            if (from.HasValue)
            {
                filtered = filtered.Where(item => item.OccurredAt >= from.Value);
            }

            if (to.HasValue)
            {
                filtered = filtered.Where(item => item.OccurredAt <= to.Value);
            }

            if (!string.IsNullOrWhiteSpace(cmdType))
            {
                filtered = filtered.Where(item =>
                    item.CmdType.Equals(cmdType.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(devIp))
            {
                filtered = filtered.Where(item =>
                    item.DevIp.Equals(devIp.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            if (devType.HasValue)
            {
                filtered = filtered.Where(item => item.DevType == devType.Value);
            }

            if (devPort.HasValue)
            {
                filtered = filtered.Where(item => item.DevPort == devPort.Value);
            }

            var matched = filtered.ToList();
            var items = matched
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .ToArray();

            return new DeviceWriteAuditQueryResponse(
                _identity.InstanceId,
                matched.Count,
                safePage,
                safePageSize,
                items);
        }
    }
}
