using NvrGateway.Contracts;
using NvrGateway.Core;

namespace NvrGateway.Api.Middleware;

/// <summary>网关统一异常响应与可选 API Key 校验中间件。</summary>
internal static class GatewayMiddlewareExtensions
{
    public static IApplicationBuilder UseNvrGatewayErrorHandling(this WebApplication app)
    {
        var identity = app.Services.GetRequiredService<RuntimeIdentity>();
        var logger = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("NvrGateway.ApiErrors");

        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Nvr-Instance-Id"] = identity.InstanceId.ToString();

            try
            {
                await next(context);
            }
            catch (GatewayException exception)
            {
                if (context.Response.HasStarted)
                {
                    throw;
                }

                context.Response.StatusCode = exception.StatusCode;
                await context.Response.WriteAsJsonAsync(
                    new ApiError(exception.Code, exception.Message, context.TraceIdentifier, exception.Details));
            }
            catch (BadHttpRequestException exception)
            {
                if (context.Response.HasStarted)
                {
                    throw;
                }

                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(
                    new ApiError("VALIDATION_ERROR", exception.Message, context.TraceIdentifier));
            }
            catch (Exception exception)
            {
                if (context.Response.HasStarted)
                {
                    throw;
                }

                logger.LogError(exception, "Unhandled API error for trace {TraceId}", context.TraceIdentifier);
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(
                    new ApiError("INTERNAL_ERROR", "An unexpected server error occurred.", context.TraceIdentifier));
            }
        });

        return app;
    }

    public static IApplicationBuilder UseNvrGatewayApiKey(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<GatewayOptions>();

        app.Use(async (context, next) =>
        {
            // ApiKey 为空时关闭鉴权，方便本机调试；对外部署时应同时启用 HTTPS。
            if (!string.IsNullOrEmpty(options.ApiKey) &&
                context.Request.Path.StartsWithSegments("/api"))
            {
                var supplied = context.Request.Headers["X-Api-Key"].ToString();
                if (!string.Equals(supplied, options.ApiKey, StringComparison.Ordinal))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(
                        new ApiError("UNAUTHORIZED", "A valid X-Api-Key header is required.", context.TraceIdentifier));
                    return;
                }
            }

            await next(context);
        });

        return app;
    }
}
