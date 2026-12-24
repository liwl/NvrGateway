namespace NvrGateway.Contracts;

/// <summary>Web 管理界面或调用方登录运行实例的请求。</summary>
public sealed class LoginRequest
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string CaptchaId { get; set; } = string.Empty;
    public string CaptchaCode { get; set; } = string.Empty;
}

/// <summary>登录成功后签发的短期内存会话令牌。</summary>
public sealed record LoginResponse(
    string Token,
    string Username,
    DateTimeOffset ExpiresAt);

/// <summary>当前内存会话令牌的信息。</summary>
public sealed record SessionInfoResponse(
    string Username,
    DateTimeOffset ExpiresAt);
