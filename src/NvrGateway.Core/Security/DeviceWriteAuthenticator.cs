using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace NvrGateway.Core.Security;

/// <summary>写命令鉴权结果；Actor 只记录非敏感主体标识。</summary>
public sealed record DeviceWriteAuthResult(bool IsAuthorized, string Actor, string ErrorMessage);

/// <summary>
/// 兼容接口写命令鉴权：有效 X-Api-Key 或有效 Bearer 会话令牌；
/// 未配置 ApiKey 时仅允许回环地址写请求。
/// </summary>
public sealed class DeviceWriteAuthenticator
{
    public const string ApiKeyActor = "api-key";
    public const string LoopbackActor = "loopback";
    public const string AnonymousActor = "anonymous";
    public const string UnauthorizedMessage = "写操作需要有效的 X-Api-Key 或会话令牌";

    private readonly GatewayOptions _options;
    private readonly SessionTokenService _tokens;

    public DeviceWriteAuthenticator(GatewayOptions options, SessionTokenService tokens)
    {
        _options = options;
        _tokens = tokens;
    }

    public DeviceWriteAuthResult Authenticate(HttpContext context)
    {
        var suppliedKey = context.Request.Headers["X-Api-Key"].ToString();
        if (!string.IsNullOrEmpty(_options.ApiKey) && FixedTimeEquals(suppliedKey, _options.ApiKey))
        {
            return new DeviceWriteAuthResult(true, ApiKeyActor, string.Empty);
        }

        var bearer = SessionTokenService.ExtractBearer(context);
        if (_tokens.TryValidate(bearer, out var username, out _))
        {
            return new DeviceWriteAuthResult(true, $"bearer:{username}", string.Empty);
        }

        if (string.IsNullOrEmpty(_options.ApiKey) && IsLoopback(context.Connection.RemoteIpAddress))
        {
            return new DeviceWriteAuthResult(true, LoopbackActor, string.Empty);
        }

        return new DeviceWriteAuthResult(false, AnonymousActor, UnauthorizedMessage);
    }

    private static bool IsLoopback(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return IPAddress.IsLoopback(address);
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }
}
