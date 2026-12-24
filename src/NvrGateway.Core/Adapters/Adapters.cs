using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>传递给厂商适配器的一次登录参数，仅在内存中使用。</summary>
public sealed record AdapterConnectionRequest(
    string DeviceId,
    NvrBrand Brand,
    string Host,
    int Port,
    string Username,
    string Password);

/// <summary>统一后的厂商登录结果。</summary>
public sealed record AdapterLoginResult(
    bool Success,
    bool AuthenticationFailed,
    string? SessionToken,
    ConnectionError? Error);

/// <summary>轻量长连接健康探测结果。</summary>
public sealed record AdapterProbeResult(
    bool Online,
    ConnectionError? Error);

/// <summary>
/// 厂商 SDK 主动上报的连接状态变化。
/// SessionToken 用于把原生登录句柄安全地映射回当前内存会话。
/// </summary>
public sealed record AdapterConnectionNotification(
    string SessionToken,
    bool Online,
    string? VendorCode = null);

/// <summary>各厂商 SDK 必须实现的最小能力，不包含视频预览或码流接口。</summary>
public interface INvrAdapter
{
    Task<AdapterLoginResult> LoginAsync(
        AdapterConnectionRequest request,
        CancellationToken cancellationToken);

    Task LogoutAsync(
        string sessionToken,
        CancellationToken cancellationToken);

    Task<AdapterProbeResult> ProbeAsync(
        string sessionToken,
        string host,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<NvrChannelStatus>> GetChannelsAsync(
        string sessionToken,
        string host,
        CancellationToken cancellationToken);
}

/// <summary>按品牌选择适配器，并汇总厂商 SDK 的连接状态回调。</summary>
public interface INvrAdapterFactory
{
    /// <summary>
    /// 原生 SDK 的断线或重连回调。事件处理方不得在厂商回调线程中执行耗时操作。
    /// </summary>
    event Action<AdapterConnectionNotification>? ConnectionStateChanged;

    INvrAdapter Get(NvrBrand brand);
}

/// <summary>真实厂商适配器和模拟适配器的统一入口。</summary>
public sealed class NvrAdapterFactory : INvrAdapterFactory
{
    private readonly GatewayOptions _options;
    private readonly SimulatedNvrAdapter _simulator;
    private readonly HikvisionNvrAdapter _hikvision;
    private readonly DahuaNvrAdapter _dahua;
    private readonly UniviewNvrAdapter _uniview;

    public NvrAdapterFactory(
        GatewayOptions options,
        SimulatedNvrAdapter simulator,
        HikvisionNvrAdapter hikvision,
        DahuaNvrAdapter dahua,
        UniviewNvrAdapter uniview)
    {
        _options = options;
        _simulator = simulator;
        _hikvision = hikvision;
        _dahua = dahua;
        _uniview = uniview;

        // 三个 SDK 的回调统一转发给 SessionManager，上层无需理解原生登录句柄。
        _hikvision.ConnectionStateChanged += ForwardConnectionStateChanged;
        _dahua.ConnectionStateChanged += ForwardConnectionStateChanged;
        _uniview.ConnectionStateChanged += ForwardConnectionStateChanged;
    }

    public event Action<AdapterConnectionNotification>? ConnectionStateChanged;

    public INvrAdapter Get(NvrBrand brand)
    {
        if (_options.SimulatorEnabled)
        {
            return _simulator;
        }

        return brand switch
        {
            NvrBrand.Hikvision => _hikvision,
            NvrBrand.Dahua => _dahua,
            NvrBrand.Uniview => _uniview,
            _ => throw new ArgumentOutOfRangeException(nameof(brand), brand, "Unsupported NVR brand.")
        };
    }

    private void ForwardConnectionStateChanged(AdapterConnectionNotification notification)
        => ConnectionStateChanged?.Invoke(notification);
}
