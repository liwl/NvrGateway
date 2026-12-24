using NvrGateway.Contracts;
using NvrGateway.Core;

namespace NvrGateway.Api.Endpoints;

/// <summary>运行信息和进程健康检查端点。</summary>
internal static class RuntimeEndpoints
{
    public static IEndpointRouteBuilder MapRuntimeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/", (RuntimeIdentity identity) => Results.Ok(new
        {
            service = "NvrGateway",
            instanceId = identity.InstanceId,
            documentation = "/api/v1/runtime"
        }));

        endpoints.MapGet("/api/v1/runtime", (
            RuntimeIdentity identity,
            SessionManager sessions,
            GatewayOptions options) => Results.Ok(new RuntimeInfoResponse(
                identity.InstanceId,
                identity.StartedAt,
                sessions.Count,
                options.MaxSessions,
                options.SimulatorEnabled)));

        endpoints.MapGet("/health/live", (RuntimeIdentity identity) => Results.Ok(new
        {
            status = "Healthy",
            instanceId = identity.InstanceId
        }));

        endpoints.MapGet("/health/ready", (
            RuntimeIdentity identity,
            GatewayOptions options) => Results.Ok(new
        {
            status = "Ready",
            instanceId = identity.InstanceId,
            simulator = options.SimulatorEnabled
        }));

        return endpoints;
    }
}
