using NvrGateway.Contracts;
using NvrGateway.Core;
using NvrGateway.Core.Security;

namespace NvrGateway.Api.Endpoints;

/// <summary>Web 管理界面的图形验证码与内存会话登录端点。</summary>
internal static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/auth/captcha", (
            HttpContext context,
            SessionTokenService tokens,
            CaptchaService captchas) =>
        {
            if (!tokens.LoginEnabled)
            {
                throw new GatewayException(
                    StatusCodes.Status503ServiceUnavailable,
                    "AUTH_LOGIN_DISABLED",
                    "Web UI session login is not configured on this instance.");
            }

            var (challengeId, svg) = captchas.Issue();
            context.Response.Headers["X-Nvr-Captcha-Id"] = challengeId;
            context.Response.Headers.CacheControl = "no-store";
            return Results.Content(svg, "image/svg+xml");
        });

        endpoints.MapPost("/api/v1/auth/login", (
            LoginRequest request,
            HttpContext context,
            SessionTokenService tokens,
            CaptchaService captchas) =>
        {
            if (!tokens.LoginEnabled)
            {
                throw new GatewayException(
                    StatusCodes.Status503ServiceUnavailable,
                    "AUTH_LOGIN_DISABLED",
                    "Web UI session login is not configured on this instance.");
            }

            var clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (tokens.IsLockedOut(clientKey))
            {
                throw new GatewayException(
                    StatusCodes.Status429TooManyRequests,
                    "AUTH_TOO_MANY_ATTEMPTS",
                    "Too many failed login attempts. Try again shortly.");
            }

            var captchaResult = captchas.Validate(request.CaptchaId, request.CaptchaCode);
            if (captchaResult != CaptchaResult.Valid)
            {
                tokens.RecordFailure(clientKey);
                var (code, message, status) = captchaResult switch
                {
                    CaptchaResult.Missing => ("CAPTCHA_REQUIRED", "A captcha code is required.", StatusCodes.Status400BadRequest),
                    CaptchaResult.Expired => ("CAPTCHA_EXPIRED", "The captcha expired or was already used.", StatusCodes.Status401Unauthorized),
                    _ => ("CAPTCHA_INVALID", "The captcha code is invalid.", StatusCodes.Status401Unauthorized)
                };

                throw new GatewayException(status, code, message);
            }

            var result = tokens.TryLogin(request);
            if (result is null)
            {
                tokens.RecordFailure(clientKey);
                throw new GatewayException(
                    StatusCodes.Status401Unauthorized,
                    "AUTH_INVALID_CREDENTIALS",
                    "The supplied username or password is invalid.");
            }

            tokens.RecordSuccess(clientKey);
            return Results.Ok(result);
        });

        endpoints.MapPost("/api/v1/auth/logout", (HttpContext context, SessionTokenService tokens) =>
        {
            tokens.Revoke(SessionTokenService.ExtractBearer(context));
            return Results.NoContent();
        });

        endpoints.MapGet("/api/v1/auth/session", (HttpContext context, SessionTokenService tokens) =>
        {
            if (!tokens.TryValidate(SessionTokenService.ExtractBearer(context), out var username, out var expiresAt))
            {
                throw new GatewayException(
                    StatusCodes.Status401Unauthorized,
                    "UNAUTHORIZED",
                    "A valid session token is required.");
            }

            return Results.Ok(new SessionInfoResponse(username!, expiresAt!.Value));
        });

        return endpoints;
    }
}
