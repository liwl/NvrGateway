using NvrGateway.Contracts;
using NvrGateway.Core;

namespace NvrGateway.Api.Endpoints;

/// <summary>已有连接会话上的设备配置写入端点：通道名称、设备校时与录像计划。</summary>
internal static class DeviceConfigEndpoints
{
    public static IEndpointRouteBuilder MapDeviceConfigEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut("/api/v1/connections/{deviceId}/channels/{channelNo:int}/name", async (
            string deviceId,
            int channelNo,
            UpdateChannelNameRequest request,
            SessionManager sessions,
            CancellationToken cancellationToken) =>
            Results.Ok(await sessions.UpdateChannelNameAsync(
                deviceId, channelNo, request, cancellationToken)));

        endpoints.MapPost("/api/v1/connections/{deviceId}/time/adjust", async (
            string deviceId,
            SessionManager sessions,
            CancellationToken cancellationToken) =>
            Results.Ok(await sessions.AdjustDeviceTimeAsync(deviceId, cancellationToken)));

        endpoints.MapPut("/api/v1/connections/{deviceId}/channels/{channelNo:int}/record-schedule", async (
            string deviceId,
            int channelNo,
            UpdateRecordScheduleRequest request,
            SessionManager sessions,
            CancellationToken cancellationToken) =>
            Results.Ok(await sessions.UpdateRecordScheduleAsync(
                deviceId, channelNo, request, cancellationToken)));

        return endpoints;
    }
}
