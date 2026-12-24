using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 不依赖真实设备的开发测试适配器，仅在 <see cref="GatewayOptions.SimulatorEnabled"/>
/// 为 <see langword="true"/> 时使用。
/// </summary>
public sealed class SimulatedNvrAdapter : INvrAdapter
{
    /// <summary>模拟一次设备登录，并允许通过特殊密码或地址触发失败场景。</summary>
    public async Task<AdapterLoginResult> LoginAsync(
        AdapterConnectionRequest request,
        CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);

        if (request.Password.Equals("invalid", StringComparison.OrdinalIgnoreCase) ||
            request.Password.Equals("bad", StringComparison.OrdinalIgnoreCase))
        {
            return new AdapterLoginResult(
                false,
                true,
                null,
                new ConnectionError(
                    "CONNECTION_AUTHENTICATION_FAILED",
                    "The simulated device rejected the credentials.",
                    "SIM_AUTH"));
        }

        if (request.Host.Contains("offline", StringComparison.OrdinalIgnoreCase) ||
            request.Host.Contains("unreachable", StringComparison.OrdinalIgnoreCase))
        {
            return new AdapterLoginResult(
                false,
                false,
                null,
                new ConnectionError(
                    "VENDOR_OPERATION_FAILED",
                    "The simulated device is unreachable.",
                    "SIM_OFFLINE"));
        }

        return new AdapterLoginResult(
            true,
            false,
            $"{request.Brand}:{request.DeviceId}:{Guid.NewGuid():N}",
            null);
    }

    /// <summary>模拟器没有原生句柄，注销时只检查取消信号。</summary>
    public Task LogoutAsync(string sessionToken, CancellationToken cancellationToken)
    {
        _ = sessionToken;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>根据地址中的测试关键字返回模拟保活结果。</summary>
    public Task<AdapterProbeResult> ProbeAsync(
        string sessionToken,
        string host,
        CancellationToken cancellationToken)
    {
        _ = sessionToken;
        cancellationToken.ThrowIfCancellationRequested();

        var online = !host.Contains("offline", StringComparison.OrdinalIgnoreCase) &&
                     !host.Contains("unreachable", StringComparison.OrdinalIgnoreCase);

        return Task.FromResult(
            online
                ? new AdapterProbeResult(true, null)
                : new AdapterProbeResult(
                    false,
                    new ConnectionError(
                        "VENDOR_OPERATION_FAILED",
                        "The simulated health probe failed.",
                        "SIM_PROBE")));
    }

    /// <summary>返回四路模拟通道；地址含 partial 时第二路模拟无视频。</summary>
    public Task<IReadOnlyList<NvrChannelStatus>> GetChannelsAsync(
        string sessionToken,
        string host,
        CancellationToken cancellationToken)
    {
        _ = sessionToken;
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var partial = host.Contains("partial", StringComparison.OrdinalIgnoreCase);

        IReadOnlyList<NvrChannelStatus> channels = new[]
        {
            new NvrChannelStatus(1, "Channel 1", true, SignalStatus.Normal, "SIM_OK", now),
            new NvrChannelStatus(2, "Channel 2", !partial, partial ? SignalStatus.NoVideo : SignalStatus.Normal, partial ? "SIM_NO_VIDEO" : "SIM_OK", now),
            new NvrChannelStatus(3, "Channel 3", true, SignalStatus.Normal, "SIM_OK", now),
            new NvrChannelStatus(4, "Channel 4", true, SignalStatus.Normal, "SIM_OK", now)
        };

        return Task.FromResult(channels);
    }
}
