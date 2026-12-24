using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NvrGateway.Contracts;

namespace NvrGateway.Core.Security;

/// <summary>
/// 仅存在于当前进程内存中的 Web 管理界面会话令牌服务。
/// 登录使用服务级管理员凭据换取短期随机令牌，服务重启后全部令牌失效。
/// </summary>
public sealed class SessionTokenService
{
    private const int MaxActiveTokens = 512;
    private const int MaxTrackedClients = 1024;
    private const int FailureLimit = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, SessionEntry> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FailureState> _failures = new(StringComparer.Ordinal);
    private readonly GatewayOptions _options;
    private readonly ILogger<SessionTokenService> _logger;
    private long _lastCleanupTicks;

    public SessionTokenService(GatewayOptions options, ILogger<SessionTokenService> logger)
    {
        _options = options;
        _logger = logger;
    }

    public bool LoginEnabled =>
        !string.IsNullOrWhiteSpace(_options.AdminUsername) &&
        !string.IsNullOrWhiteSpace(_options.AdminPassword);

    public LoginResponse? TryLogin(LoginRequest? request)
    {
        if (!LoginEnabled || request is null)
        {
            return null;
        }

        if (!FixedTimeEquals(request.Username ?? string.Empty, _options.AdminUsername) ||
            !FixedTimeEquals(request.Password ?? string.Empty, _options.AdminPassword))
        {
            return null;
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        var lifetime = TimeSpan.FromMinutes(Math.Clamp(_options.SessionTokenLifetimeMinutes, 5, 1440));
        var expiresAt = DateTimeOffset.UtcNow.Add(lifetime);

        _tokens[token] = new SessionEntry(_options.AdminUsername, expiresAt);
        CleanupExpired();

        _logger.LogInformation("Web UI session issued for user {Username}, expires at {ExpiresAt}",
            _options.AdminUsername, expiresAt);

        return new LoginResponse(token, _options.AdminUsername, expiresAt);
    }

    public bool TryValidate(string? token, out string? username, out DateTimeOffset? expiresAt)
    {
        username = null;
        expiresAt = null;

        if (string.IsNullOrEmpty(token) || !_tokens.TryGetValue(token, out var entry))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow >= entry.ExpiresAt)
        {
            _tokens.TryRemove(token, out _);
            return false;
        }

        username = entry.Username;
        expiresAt = entry.ExpiresAt;
        return true;
    }

    public void Revoke(string? token)
    {
        if (!string.IsNullOrEmpty(token))
        {
            _tokens.TryRemove(token, out _);
        }
    }

    public bool IsLockedOut(string clientKey)
        => _failures.TryGetValue(clientKey, out var state) &&
           DateTimeOffset.UtcNow.Ticks < Volatile.Read(ref state.LockedUntilTicks);

    public void RecordFailure(string clientKey)
    {
        var now = DateTimeOffset.UtcNow;
        var state = _failures.GetOrAdd(clientKey, _ => new FailureState());
        lock (state)
        {
            if (now - state.FirstFailureAt > LockoutDuration)
            {
                state.Count = 0;
                state.FirstFailureAt = now;
            }

            state.Count++;
            if (state.Count >= FailureLimit)
            {
                Volatile.Write(ref state.LockedUntilTicks, now.Add(LockoutDuration).Ticks);
                state.Count = 0;
                _logger.LogWarning("Web UI login throttled for remote endpoint {ClientKey}", clientKey);
            }
        }

        CleanupFailures();
    }

    public void RecordSuccess(string clientKey)
        => _failures.TryRemove(clientKey, out _);

    public static string? ExtractBearer(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = header["Bearer ".Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    private void CleanupExpired()
    {
        var nowTicks = DateTimeOffset.UtcNow.Ticks;
        if (nowTicks - Interlocked.Read(ref _lastCleanupTicks) < CleanupInterval.Ticks)
        {
            return;
        }

        Interlocked.Exchange(ref _lastCleanupTicks, nowTicks);

        foreach (var pair in _tokens)
        {
            if (pair.Value.ExpiresAt.Ticks <= nowTicks)
            {
                _tokens.TryRemove(pair.Key, out _);
            }
        }

        if (_tokens.Count > MaxActiveTokens)
        {
            foreach (var oldest in _tokens.OrderBy(item => item.Value.ExpiresAt)
                         .Take(_tokens.Count - MaxActiveTokens))
            {
                _tokens.TryRemove(oldest.Key, out _);
            }
        }
    }

    private void CleanupFailures()
    {
        if (_failures.Count <= MaxTrackedClients)
        {
            return;
        }

        var nowTicks = DateTimeOffset.UtcNow.Ticks;
        foreach (var pair in _failures)
        {
            if (Volatile.Read(ref pair.Value.LockedUntilTicks) <= nowTicks &&
                nowTicks - pair.Value.FirstFailureAt.Ticks > LockoutDuration.Ticks)
            {
                _failures.TryRemove(pair.Key, out _);
            }
        }

        if (_failures.Count > MaxTrackedClients)
        {
            foreach (var oldest in _failures.OrderBy(item => item.Value.FirstFailureAt)
                         .Take(_failures.Count - MaxTrackedClients))
            {
                _failures.TryRemove(oldest.Key, out _);
            }
        }
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }

    private sealed record SessionEntry(string Username, DateTimeOffset ExpiresAt);

    private sealed class FailureState
    {
        public int Count;
        public DateTimeOffset FirstFailureAt = DateTimeOffset.UtcNow;
        public long LockedUntilTicks;
    }
}
