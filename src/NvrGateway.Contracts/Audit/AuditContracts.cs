namespace NvrGateway.Contracts;

/// <summary>设备配置写操作的内存审计记录；不包含密码、API Key 或会话令牌。</summary>
public sealed record DeviceWriteAuditRecord(
    string AuditId,
    long Sequence,
    Guid InstanceId,
    DateTimeOffset OccurredAt,
    string TraceId,
    string ClientAddress,
    string CmdType,
    int DevType,
    string DevIp,
    int DevPort,
    int? ChannelNo,
    string Actor,
    string ActionSummary,
    int ErrorId,
    string ErrorMsg,
    string? VendorCode,
    int HttpStatus,
    long DurationMs);

/// <summary>写操作审计日志的分页查询结果，记录按发生顺序倒序排列。</summary>
public sealed record DeviceWriteAuditQueryResponse(
    Guid InstanceId,
    long TotalCount,
    int Page,
    int PageSize,
    IReadOnlyList<DeviceWriteAuditRecord> Items);
