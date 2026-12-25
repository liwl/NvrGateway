using NvrGateway.Core;

namespace NvrGateway.Api.Endpoints;

/// <summary>设备配置写操作的内存审计日志查询端点。</summary>
internal static class AuditEndpoints
{
    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/audit-logs", (
            DateTimeOffset? from,
            DateTimeOffset? to,
            string? cmdType,
            string? devIp,
            int? devType,
            int? devPort,
            int? page,
            int? pageSize,
            WriteAuditBuffer audit) => Results.Ok(
                audit.Query(
                    from,
                    to,
                    cmdType,
                    devIp,
                    devType,
                    devPort,
                    page ?? 1,
                    pageSize ?? 50)));
        return endpoints;
    }
}
