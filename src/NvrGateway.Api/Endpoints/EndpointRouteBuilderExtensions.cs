namespace NvrGateway.Api.Endpoints;

/// <summary>汇总所有 HTTP 端点分类。</summary>
internal static class EndpointRouteBuilderExtensions
{
    public static IEndpointRouteBuilder MapNvrGatewayEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapAuthEndpoints();
        endpoints.MapRuntimeEndpoints();
        endpoints.MapConnectionEndpoints();
        endpoints.MapDeviceConfigEndpoints();
        endpoints.MapChannelSnapshotEndpoints();
        endpoints.MapEventEndpoints();
        return endpoints;
    }
}
