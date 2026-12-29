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

/// <summary>写操作的统一结果；失败时携带归一后的错误与设备原始错误码。</summary>
public sealed record AdapterOperationResult(
    bool Success,
    ConnectionError? Error)
{
    public static AdapterOperationResult Ok() => new(true, null);

    public static AdapterOperationResult Fail(string code, string message, string? vendorCode = null)
        => new(false, new ConnectionError(code, message, vendorCode));
}

/// <summary>设备校时结果；除写入前读取失败外，均携带设备时间、写入目标与差值供响应和日志使用。</summary>
public sealed record AdapterTimeAdjustResult(
    bool Success,
    ConnectionError? Error,
    DateTimeOffset? DeviceTimeBefore,
    DateTimeOffset? WriteTarget,
    DateTimeOffset? DeviceTimeAfter,
    TimeSpan? Skew)
{
    public static AdapterTimeAdjustResult Ok(
        DateTimeOffset deviceTimeBefore,
        DateTimeOffset writeTarget,
        DateTimeOffset deviceTimeAfter,
        TimeSpan skew)
        => new(true, null, deviceTimeBefore, writeTarget, deviceTimeAfter, skew);

    public static AdapterTimeAdjustResult Fail(
        string code,
        string message,
        string? vendorCode = null,
        DateTimeOffset? deviceTimeBefore = null,
        DateTimeOffset? writeTarget = null,
        DateTimeOffset? deviceTimeAfter = null,
        TimeSpan? skew = null)
        => new(
            false,
            new ConnectionError(code, message, vendorCode),
            deviceTimeBefore,
            writeTarget,
            deviceTimeAfter,
            skew);
}

/// <summary>
/// 厂商 SDK 主动上报的连接状态变化。
/// SessionToken 用于把原生登录句柄安全地映射回当前内存会话。
/// </summary>
public sealed record AdapterConnectionNotification(
    string SessionToken,
    bool Online,
    string? VendorCode = null);

/// <summary>通道抓图结果；成功时携带 JPEG 字节，失败时携带归一错误与设备原始错误码。</summary>
public sealed record AdapterSnapshotResult(
    bool Success,
    ConnectionError? Error,
    byte[]? JpegBytes)
{
    public static AdapterSnapshotResult Ok(byte[] jpegBytes) => new(true, null, jpegBytes);

    public static AdapterSnapshotResult Fail(string code, string message, string? vendorCode = null)
        => new(false, new ConnectionError(code, message, vendorCode), null);
}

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

    /// <summary>
    /// 设置设备通道名称：先读取当前通道配置、只修改名称字段再写回，并回读校验。
    /// 实现方按自身字符集与 SDK 字段上限校验名称字节长度，超限返回失败且不写入。
    /// </summary>
    Task<AdapterOperationResult> SetChannelNameAsync(
        string sessionToken,
        string host,
        int channelNo,
        string name,
        CancellationToken cancellationToken);

    /// <summary>
    /// 设备校时：先读取设备当前本地时间，读取失败不得写入；按设备本地时区把网关 UTC
    /// 时间换算为设备本地时间后写入（不修改时区、夏令时与 NTP 配置），写后回读，
    /// 回读时间与写入目标偏差超过 5 秒时返回失败。Skew 为写入前设备时间与网关 UTC 的差值。
    /// </summary>
    Task<AdapterTimeAdjustResult> AdjustTimeAsync(
        string sessionToken,
        string host,
        DateTimeOffset gatewayUtcNow,
        CancellationToken cancellationToken);

    /// <summary>
    /// 配置通道录像计划：按请求整周替换目标通道的录像计划。
    /// record=0 关闭录像；record=1 按计划录像，同一天全天录像优先并忽略该日分段，
    /// 未列出日期不录像；只修改目标通道的定时录像计划，不改动其他通道及存储、码流、
    /// 报警录像配置；写入后必须回读并确认与请求语义一致。
    /// </summary>
    Task<AdapterOperationResult> SetRecordScheduleAsync(
        string sessionToken,
        string host,
        int channelNo,
        RecordSchedulePlan plan,
        CancellationToken cancellationToken);

    /// <summary>
    /// 对指定通道抓取一张主码流 JPEG 静图。不启动预览、不接收视频码流；
    /// 成功时返回 JPEG 字节，失败时返回统一错误且不得带回空图或旧图。
    /// </summary>
    Task<AdapterSnapshotResult> CaptureSnapshotAsync(
        string sessionToken,
        string host,
        int channelNo,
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
