using NvrGateway.Contracts;
using NvrGateway.Core;

namespace NvrGateway.Api.Endpoints;

/// <summary>临时设备连接及通道状态相关端点。</summary>
internal static class ConnectionEndpoints
{
    public static IEndpointRouteBuilder MapConnectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/connections", (CreateConnectionRequest request, SessionManager sessions) =>
        {
            var response = sessions.Create(request);
            return Results.Accepted(
                $"/api/v1/connections/{Uri.EscapeDataString(response.DeviceId)}",
                response);
        });

        endpoints.MapGet("/api/v1/connections", async (SessionManager sessions, CancellationToken cancellationToken) =>
            Results.Ok(await sessions.GetAllAsync(cancellationToken)));

        endpoints.MapGet("/api/v1/connections/{deviceId}", (string deviceId, SessionManager sessions) =>
            Results.Ok(sessions.Get(deviceId)));

        endpoints.MapDelete("/api/v1/connections/{deviceId}", async (
            string deviceId,
            SessionManager sessions,
            RuntimeIdentity identity,
            CancellationToken cancellationToken) =>
        {
            await sessions.DeleteAsync(deviceId, cancellationToken);
            return Results.Accepted(value: new
            {
                identity.InstanceId,
                DeviceId = deviceId,
                Status = "Removed"
            });
        });

        endpoints.MapPost("/api/v1/connections/{deviceId}/reconnect", (string deviceId, SessionManager sessions) =>
        {
            sessions.Reconnect(deviceId);
            return Results.Accepted(
                $"/api/v1/connections/{Uri.EscapeDataString(deviceId)}",
                sessions.Get(deviceId));
        });

        endpoints.MapGet("/api/v1/connections/{deviceId}/channels", (string deviceId, SessionManager sessions) =>
            Results.Ok(sessions.GetChannels(deviceId)));

        endpoints.MapPost("/api/v1/connections/{deviceId}/channels/refresh", async (
            string deviceId,
            SessionManager sessions,
            CancellationToken cancellationToken) =>
            Results.Ok(await sessions.RefreshChannelsAsync(deviceId, cancellationToken)));

        endpoints.MapPut("/api/v1/connections/{deviceId}/channel-polling", (
            string deviceId,
            UpdateChannelPollingRequest request,
            SessionManager sessions) => Results.Ok(sessions.UpdatePolling(deviceId, request)));

        return endpoints;
    }
}
