namespace NvrGateway.Contracts;

/// <summary>连接或通道操作的领域错误。</summary>
public sealed record ConnectionError(
    string Code,
    string Message,
    string? VendorCode = null);

/// <summary>HTTP API 的统一错误响应。</summary>
public sealed record ApiError(
    string Code,
    string Message,
    string TraceId,
    object? Details = null);
