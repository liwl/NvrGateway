using NvrGateway.Contracts;
using NvrGateway.Core;

namespace NvrGateway.Api.Endpoints;

/// <summary>已有连接会话上的通道抓图端点：默认返回 JPEG，也可按 JSON 返回 Base64。</summary>
internal static class ChannelSnapshotEndpoints
{
    public static IEndpointRouteBuilder MapChannelSnapshotEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/connections/{deviceId}/channels/{channelNo:int}/snapshot", async (
            string deviceId,
            int channelNo,
            string? format,
            HttpContext httpContext,
            SessionManager sessions,
            CancellationToken cancellationToken) =>
        {
            var snapshot = await sessions.CaptureChannelSnapshotAsync(
                deviceId, channelNo, cancellationToken);

            httpContext.Response.Headers["X-Nvr-Device-Id"] = snapshot.DeviceId;
            httpContext.Response.Headers["X-Nvr-Channel-No"] = snapshot.ChannelNo.ToString();
            httpContext.Response.Headers["X-Nvr-Captured-At"] = snapshot.CapturedAt.ToString("O");

            if (WantsJson(httpContext.Request, format))
            {
                return Results.Ok(new ChannelSnapshotImageResponse(
                    snapshot.InstanceId,
                    snapshot.DeviceId,
                    snapshot.ChannelNo,
                    "image/jpeg",
                    snapshot.CapturedAt,
                    snapshot.JpegBytes.Length,
                    Convert.ToBase64String(snapshot.JpegBytes)));
            }

            return Results.File(snapshot.JpegBytes, "image/jpeg");
        });

        return endpoints;
    }

    private static bool WantsJson(HttpRequest request, string? format)
    {
        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var accept = request.Headers.Accept.ToString();
        if (string.IsNullOrWhiteSpace(accept))
        {
            return false;
        }

        var wantsJpeg = accept.Contains("image/jpeg", StringComparison.OrdinalIgnoreCase);
        var wantsJson = accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
        return wantsJson && !wantsJpeg;
    }
}
