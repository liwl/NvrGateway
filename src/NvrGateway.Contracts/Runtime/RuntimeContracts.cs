namespace NvrGateway.Contracts;

/// <summary>网关进程的运行信息，不包含任何设备凭据。</summary>
public sealed record RuntimeInfoResponse(
    Guid InstanceId,
    DateTimeOffset StartedAt,
    int ActiveConnections,
    int MaxConnections,
    bool SimulatorEnabled);
