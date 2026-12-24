using System.Security.Cryptography;
using System.Text;
using NvrGateway.Contracts;
using NvrGateway.Core;
using NvrGateway.Core.Security;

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
        var tokens = app.Services.GetRequiredService<SessionTokenService>();

        app.Use(async (context, next) =>
        {
            // ApiKey 为空时关闭强制鉴权，方便本机调试；对外部署时应同时启用 HTTPS。
            // 验证码与登录端点自身使用管理员凭据校验，必须放行，以便浏览器先换取短期会话令牌。
            if (!string.IsNullOrEmpty(options.ApiKey) &&
                context.Request.Path.StartsWithSegments("/api") &&
                !context.Request.Path.StartsWithSegments("/api/v1/auth/login") &&
                !context.Request.Path.StartsWithSegments("/api/v1/auth/captcha"))
            {
                var supplied = context.Request.Headers["X-Api-Key"].ToString();
                var apiKeyValid = FixedTimeEquals(supplied, options.ApiKey);
                var bearerValid = tokens.TryValidate(
                    SessionTokenService.ExtractBearer(context), out _, out _);

                if (!apiKeyValid && !bearerValid)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(
                        new ApiError(
                            "UNAUTHORIZED",
                            "A valid X-Api-Key header or session token is required.",
                            context.TraceIdentifier));
                    return;
                }
            }

            await next(context);
        });

        return app;
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }
}
