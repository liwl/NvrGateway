using NvrGateway.Contracts;
using NvrGateway.Core;

namespace NvrGateway.Api.Endpoints;

/// <summary>运行期内存事件的增量查询端点。</summary>
internal static class EventEndpoints
{
    public static IEndpointRouteBuilder MapEventEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/events", (
            string? deviceId,
            RuntimeEventType? type,
            long? afterSequence,
            int? limit,
            RuntimeEventBuffer events) => Results.Ok(
                events.Query(deviceId, type, Math.Max(0, afterSequence ?? 0), limit ?? 100)));
        return endpoints;
    }
}
