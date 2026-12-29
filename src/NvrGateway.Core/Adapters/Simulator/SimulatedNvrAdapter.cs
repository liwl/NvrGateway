using System.Collections.Concurrent;
using System.Text;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 不依赖真实设备的开发测试适配器，仅在 <see cref="GatewayOptions.SimulatorEnabled"/>
/// 为 <see langword="true"/> 时使用。
/// </summary>
public sealed class SimulatedNvrAdapter : INvrAdapter
{
    private const int SimulatedChannelCount = 4;
    private const int TimeReadBackToleranceSeconds = 5;
    private static readonly TimeSpan SimulatedTimeZoneOffset = TimeSpan.FromHours(8);
    // 模拟设备初始快 95 秒，便于在校时日志中看到明显的设备时间与网关时间差值。
    private static readonly TimeSpan SimulatedInitialDrift = TimeSpan.FromSeconds(95);

    /// <summary>按主机名保存的模拟通道名称，进程内共享，服务重启后恢复默认名称。</summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, string>> _channelNames =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按主机名保存的模拟设备时区偏移，默认东八区。</summary>
    private readonly ConcurrentDictionary<string, TimeSpan> _timeZoneOffsets =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按主机名保存的模拟设备时钟漂移，校时成功后清零。</summary>
    private readonly ConcurrentDictionary<string, TimeSpan> _timeDrifts =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按主机名与通道保存的模拟录像计划，进程内共享，服务重启后恢复默认（关闭录像）。</summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, RecordSchedulePlan>> _recordPlans =
        new(StringComparer.OrdinalIgnoreCase);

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
        var names = GetNames(host);

        IReadOnlyList<NvrChannelStatus> channels = new[]
        {
            new NvrChannelStatus(1, names[1], true, SignalStatus.Normal, "SIM_OK", now),
            new NvrChannelStatus(2, names[2], !partial, partial ? SignalStatus.NoVideo : SignalStatus.Normal, partial ? "SIM_NO_VIDEO" : "SIM_OK", now),
            new NvrChannelStatus(3, names[3], true, SignalStatus.Normal, "SIM_OK", now),
            new NvrChannelStatus(4, names[4], true, SignalStatus.Normal, "SIM_OK", now)
        };

        return Task.FromResult(channels);
    }

    /// <summary>
    /// 模拟设置通道名称：按会话令牌里的品牌选择字节上限，地址含 readback 时模拟设备未生效以触发回读不一致。
    /// </summary>
    public Task<AdapterOperationResult> SetChannelNameAsync(
        string sessionToken,
        string host,
        int channelNo,
        string name,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var brand = ResolveBrand(sessionToken);
        var maxBytes = brand == NvrBrand.Uniview ? 63 : 31;
        var byteCount = Encoding.UTF8.GetByteCount(name);
        if (byteCount == 0)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "INVALID_CHANNEL_NAME",
                "通道名称不能为空",
                "SIM_NAME_EMPTY"));
        }

        if (byteCount > maxBytes)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "INVALID_CHANNEL_NAME",
                $"通道名称字节长度 {byteCount} 超过上限 {maxBytes} 字节",
                "SIM_NAME_TOO_LONG"));
        }

        if (channelNo < 1 || channelNo > SimulatedChannelCount)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "CHANNEL_NOT_FOUND",
                $"通道不存在: {channelNo}",
                "SIM_CHANNEL_NOT_FOUND"));
        }

        var names = GetNames(host);
        if (!host.Contains("readback", StringComparison.OrdinalIgnoreCase))
        {
            names[channelNo] = name;
        }

        // 写后回读：地址含 readback 时设备未应用新名称，模拟回读不一致。
        var readBack = names[channelNo];
        if (!string.Equals(readBack, name, StringComparison.Ordinal))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VERIFY_FAILED",
                $"回读通道名称不一致: 期望 \"{name}\"，实际 \"{readBack}\"",
                "SIM_READBACK_MISMATCH"));
        }

        return Task.FromResult(AdapterOperationResult.Ok());
    }

    /// <summary>
    /// 模拟设备校时：设备时钟 = 网关 UTC + 时区偏移 + 漂移；地址含 timefail 模拟读取失败，
    /// 含 timewritefail 模拟写入失败，含 timeskew 模拟设备未应用新时间导致回读超差。
    /// </summary>
    public Task<AdapterTimeAdjustResult> AdjustTimeAsync(
        string sessionToken,
        string host,
        DateTimeOffset gatewayUtcNow,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var utcWall = DeviceTimeMath.TruncateToUtcSecond(gatewayUtcNow);
        var gatewayUtc = new DateTimeOffset(utcWall, TimeSpan.Zero);

        if (host.Contains("timefail", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "读取模拟设备时间失败。",
                "SIM_TIME_READ_FAILED"));
        }

        var zoneOffset = _timeZoneOffsets.GetOrAdd(host, _ => SimulatedTimeZoneOffset);
        var drift = _timeDrifts.GetOrAdd(host, _ => SimulatedInitialDrift);
        var targetWall = utcWall + zoneOffset;
        var target = DeviceTimeMath.AtOffset(targetWall, zoneOffset);
        var deviceBefore = DeviceTimeMath.AtOffset(targetWall + drift, zoneOffset);
        var skew = deviceBefore - gatewayUtc;

        if (host.Contains("timewritefail", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "写入模拟设备时间失败。",
                "SIM_TIME_WRITE_FAILED",
                deviceBefore,
                target,
                null,
                skew));
        }

        if (host.Contains("timeskew", StringComparison.OrdinalIgnoreCase))
        {
            // 设备未应用新时间，回读仍为旧时间，模拟回读偏差超过 5 秒。
            var deviation = deviceBefore - target;
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VERIFY_FAILED",
                $"回读模拟设备时间与写入目标偏差 {Math.Abs(deviation.TotalSeconds):0} 秒，超过 {TimeReadBackToleranceSeconds} 秒。",
                "SIM_TIME_READBACK_MISMATCH",
                deviceBefore,
                target,
                deviceBefore,
                skew));
        }

        // 写入成功：重置漂移，回读与写入目标一致。
        _timeDrifts[host] = TimeSpan.Zero;
        return Task.FromResult(AdapterTimeAdjustResult.Ok(deviceBefore, target, target, skew));
    }

    /// <summary>
    /// 模拟配置通道录像计划：地址含 recwritefail 模拟写入失败，含 recreadback 模拟设备未应用导致回读不一致；
    /// 其余情况保存规范化后的计划并回读确认语义一致。
    /// </summary>
    public Task<AdapterOperationResult> SetRecordScheduleAsync(
        string sessionToken,
        string host,
        int channelNo,
        RecordSchedulePlan plan,
        CancellationToken cancellationToken)
    {
        _ = sessionToken;
        cancellationToken.ThrowIfCancellationRequested();

        if (channelNo < 1 || channelNo > SimulatedChannelCount)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "CHANNEL_NOT_FOUND",
                $"通道不存在: {channelNo}",
                "SIM_CHANNEL_NOT_FOUND"));
        }

        if (host.Contains("recwritefail", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "写入模拟设备录像计划失败。",
                "SIM_RECORDSCHED_WRITE_FAILED"));
        }

        var plans = GetRecordPlans(host);
        var expected = RecordScheduleRules.Canonicalize(plan);
        var current = plans.GetOrAdd(channelNo, static _ => RecordScheduleRules.CreateEmpty());

        if (host.Contains("recreadback", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VERIFY_FAILED",
                $"回读模拟设备录像计划不一致：期望 {RecordScheduleRules.Describe(expected)}，实际 {RecordScheduleRules.Describe(current)}。",
                "SIM_RECORDSCHED_MISMATCH"));
        }

        plans[channelNo] = expected;
        var readBack = plans[channelNo];
        if (!RecordScheduleRules.AreEquivalent(plan, readBack))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VERIFY_FAILED",
                $"回读模拟设备录像计划不一致：期望 {RecordScheduleRules.Describe(plan)}，实际 {RecordScheduleRules.Describe(readBack)}。",
                "SIM_RECORDSCHED_MISMATCH"));
        }

        return Task.FromResult(AdapterOperationResult.Ok());
    }

    /// <summary>
    /// 模拟通道抓图：地址含 snapfail 时失败；partial 设备的第 2 路无视频时拒绝抓图；
    /// 其余通道返回内置 JPEG。
    /// </summary>
    public Task<AdapterSnapshotResult> CaptureSnapshotAsync(
        string sessionToken,
        string host,
        int channelNo,
        CancellationToken cancellationToken)
    {
        _ = sessionToken;
        cancellationToken.ThrowIfCancellationRequested();

        if (channelNo < 1 || channelNo > SimulatedChannelCount)
        {
            return Task.FromResult(AdapterSnapshotResult.Fail(
                "CHANNEL_NOT_FOUND",
                $"通道不存在: {channelNo}",
                "SIM_CHANNEL_NOT_FOUND"));
        }

        if (host.Contains("snapfail", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AdapterSnapshotResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "模拟设备抓图失败。",
                "SIM_SNAP_FAILED"));
        }

        var partial = host.Contains("partial", StringComparison.OrdinalIgnoreCase);
        if (partial && channelNo == 2)
        {
            return Task.FromResult(AdapterSnapshotResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "模拟通道当前无视频，无法抓图。",
                "SIM_NO_VIDEO"));
        }

        return Task.FromResult(JpegImage.FromBytes(LoadSimulatedJpeg(), "SIM"));
    }

    private ConcurrentDictionary<int, RecordSchedulePlan> GetRecordPlans(string host)
    {
        return _recordPlans.GetOrAdd(host, static _ => new ConcurrentDictionary<int, RecordSchedulePlan>());
    }

    private ConcurrentDictionary<int, string> GetNames(string host)
    {
        return _channelNames.GetOrAdd(host, static _ => new ConcurrentDictionary<int, string>(new Dictionary<int, string>
        {
            [1] = "Channel 1",
            [2] = "Channel 2",
            [3] = "Channel 3",
            [4] = "Channel 4"
        }));
    }

    private static NvrBrand ResolveBrand(string sessionToken)
    {
        var separator = sessionToken.IndexOf(':');
        var brandText = separator > 0 ? sessionToken[..separator] : sessionToken;
        return Enum.TryParse<NvrBrand>(brandText, ignoreCase: true, out var brand)
            ? brand
            : NvrBrand.Hikvision;
    }

    private static byte[] LoadSimulatedJpeg()
    {
        var assembly = typeof(SimulatedNvrAdapter).Assembly;
        using var stream = assembly.GetManifestResourceStream("NvrGateway.Core.Adapters.Simulator.sim-snap.jpg")
            ?? throw new InvalidOperationException("The simulated snapshot JPEG resource is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
