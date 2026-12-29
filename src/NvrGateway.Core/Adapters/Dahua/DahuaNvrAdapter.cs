using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 大华 NetSDK 接入层。登录句柄按原生 LLONG 使用 64 位整数，避免 x64 进程中句柄截断。
/// </summary>
public sealed class DahuaNvrAdapter : INvrAdapter, IDisposable
{
    private const int MaxChannelNameCount = 256;
    private const int ChannelNameLength = 32;
    // 32 字节名称块需留结尾 0，实际名称最多 31 字节。
    private const int ChannelNameMaxBytes = ChannelNameLength - 1;
    // CLIENT_SetupChannelName 一次下发 16 个 32 字节通道名称块，共 512 字节。
    private const int SetupChannelNameMaxChannels = 16;
    private const int SetupChannelNameBufferSize = SetupChannelNameMaxChannels * ChannelNameLength;
    private const int CameraStateQueryType = 0x0E;   // NET_QUERY_GET_CAMERA_STATE
    private const int CameraStateMaxChannels = 1024; // NET_MAX_CAMERA_CHANNEL_NUM
    private const int CameraStateInputSize = 12 + 4 * CameraStateMaxChannels;
    private const int CameraStateSize = 1032;        // NET_CAMERA_STATE_INFO: nChannel + emConnectionState + szReserved[1024]
    private const int DeviceOnlineState = 0x0035;    // NET_DEVSTATE_ONLINE：返回 DWORD，1 在线 / 0 断线
    private const int TimeReadBackToleranceSeconds = 5;
    // 定时录像配置（CFG_CMD_RECORD = "Record"，对应 CFG_RECORD_INFO）。
    private const string RecordConfigCommand = "Record";
    private const int RecordConfigStructSize = 2704;
    private const int DevConfigBufferSize = 512 * 1024;
    private const int RecordChannelOffset = 0;
    private const int RecordTimeSectionOffset = 4;
    private const int RecordDaysPerWeek = 7;
    private const int RecordTimeSectionsPerDay = 6;
    private const int RecordTimeSectionSize = 28;
    private const uint TimedRecordMask = 1u << 2;    // dwRecordMask Bit2：定时录像

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly byte[] ConfigBufferZeros = new byte[DevConfigBufferSize];

    private readonly record struct DahuaRecordSection(
        uint Mask,
        int BeginHour,
        int BeginMinute,
        int BeginSecond,
        int EndHour,
        int EndMinute,
        int EndSecond);

    private readonly ConcurrentDictionary<string, DahuaSession> _sessions = new();
    private readonly ConcurrentDictionary<long, DahuaSession> _sessionsByLoginId = new();
    private readonly ConcurrentDictionary<long, DahuaPendingSnap> _pendingSnaps = new();
    private readonly object _initializationLock = new();
    private readonly ILogger<DahuaNvrAdapter> _logger;
    private readonly DahuaNative.DisconnectCallback _disconnectCallback;
    private readonly DahuaNative.ReconnectCallback _reconnectCallback;
    private readonly DahuaNative.SnapRevCallback _snapRevCallback;
    private int _snapSerial;
    private bool _initialized;
    private bool _disposed;

    static DahuaNvrAdapter()
    {
        // 大华设备返回的通道名称可能是 GBK 编码，.NET 6 需要显式注册代码页提供程序。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public DahuaNvrAdapter(ILogger<DahuaNvrAdapter> logger)
    {
        _logger = logger;
        NativeSdkLibraryResolver.EnsureRegistered();
        _disconnectCallback = OnDisconnected;
        _reconnectCallback = OnReconnected;
        _snapRevCallback = OnSnapReceived;
    }

    public event Action<AdapterConnectionNotification>? ConnectionStateChanged;

    public Task<AdapterLoginResult> LoginAsync(
        AdapterConnectionRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            EnsureInitialized();
            var deviceInfo = DahuaDeviceInfoEx.Create();
            var loginError = 0;
            var loginId = DahuaNative.CLIENT_LoginEx2(
                request.Host,
                checked((ushort)request.Port),
                request.Username,
                request.Password,
                DahuaLoginMode.Tcp,
                IntPtr.Zero,
                ref deviceInfo,
                ref loginError);

            if (loginId == 0)
            {
                return Task.FromResult(LoginFailed(loginError, DahuaNative.CLIENT_GetLastError()));
            }

            var token = Guid.NewGuid().ToString("N");
            var session = new DahuaSession(token, loginId, Math.Max(0, deviceInfo.ChannelCount));
            _sessions[token] = session;
            _sessionsByLoginId[loginId] = session;
            return Task.FromResult(new AdapterLoginResult(true, false, token, null));
        }
        catch (Exception exception) when (IsSdkLoadException(exception))
        {
            _logger.LogError(exception, "Failed to load Dahua NetSDK");
            return Task.FromResult(SdkUnavailable(exception));
        }
    }

    public Task LogoutAsync(string sessionToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_sessions.TryRemove(sessionToken, out var session))
        {
            _sessionsByLoginId.TryRemove(session.LoginId, out _);
            DahuaNative.CLIENT_Logout(session.LoginId);
        }

        return Task.CompletedTask;
    }

    public Task<AdapterProbeResult> ProbeAsync(
        string sessionToken,
        string host,
        CancellationToken cancellationToken)
    {
        _ = host;
        cancellationToken.ThrowIfCancellationRequested();

        if (!_sessions.TryGetValue(sessionToken, out var session))
        {
            return Task.FromResult(new AdapterProbeResult(
                false,
                new ConnectionError(
                    "VENDOR_SESSION_NOT_FOUND",
                    "The Dahua SDK session no longer exists.")));
        }

        if (!session.Connected)
        {
            return Task.FromResult(new AdapterProbeResult(
                false,
                new ConnectionError(
                    "VENDOR_CONNECTION_LOST",
                    "Dahua SDK reported that the device connection was lost.",
                    "DAHUA_DISCONNECTED")));
        }

        var deviceTime = new DahuaTime();
        if (DahuaNative.CLIENT_QueryDeviceTime(session.LoginId, ref deviceTime, 3_000))
        {
            return Task.FromResult(new AdapterProbeResult(true, null));
        }

        var error = DahuaNative.CLIENT_GetLastError();
        return Task.FromResult(new AdapterProbeResult(
            false,
            new ConnectionError(
                "VENDOR_OPERATION_FAILED",
                "Dahua health probe failed.",
                $"DAHUA_0x{error:X8}")));
    }

    public Task<IReadOnlyList<NvrChannelStatus>> GetChannelsAsync(
        string sessionToken,
        string host,
        CancellationToken cancellationToken)
    {
        _ = host;
        cancellationToken.ThrowIfCancellationRequested();
        var session = GetSession(sessionToken);

        // 通道名称：CLIENT_QueryChannelName 按通道顺序返回固定 32 字节的名称块。
        var (names, nameCount) = ReadChannelNames(session.LoginId);
        var channelCount = Math.Max(session.ChannelCount, nameCount);
        if (channelCount <= 0)
        {
            return Task.FromResult<IReadOnlyList<NvrChannelStatus>>(Array.Empty<NvrChannelStatus>());
        }

        // 通道在线状态：优先 CLIENT_QueryDevInfo(NET_QUERY_GET_CAMERA_STATE)；
        // 设备或固件不支持时状态置为未知，而不是让整次通道刷新失败。
        var states = TryReadCameraStates(session.LoginId, channelCount);
        var zeroBased = states is { Count: > 0 } && !states.ContainsKey(1) && states.ContainsKey(0);

        // 单通道设备（IPC）：固件不支持按通道查状态时，设备在线即通道在线。
        var singleChannelOnline = states is null && channelCount == 1
            ? ReadDeviceOnline(session.LoginId)
            : null;

        var observedAt = DateTimeOffset.UtcNow;
        var channels = new List<NvrChannelStatus>(channelCount);
        for (var channelNo = 1; channelNo <= channelCount; channelNo++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int? cameraState = null;
            if (states is not null)
            {
                var key = zeroBased ? channelNo - 1 : channelNo;
                if (states.TryGetValue(key, out var value))
                {
                    cameraState = value;
                }
            }

            var (online, signalStatus, vendorStatus) = states is not null
                ? MapCameraState(cameraState)
                : singleChannelOnline switch
                {
                    true => ((bool?)true, SignalStatus.Normal, "DAHUA_DEVICE_ONLINE"),
                    false => ((bool?)false, SignalStatus.Offline, "DAHUA_DEVICE_OFFLINE"),
                    _ => MapCameraState(null)
                };
            var name = channelNo <= nameCount ? names[channelNo - 1] : null;
            channels.Add(new NvrChannelStatus(
                channelNo,
                name,
                online,
                signalStatus,
                vendorStatus,
                observedAt));
        }

        return Task.FromResult<IReadOnlyList<NvrChannelStatus>>(channels);
    }

    public Task<AdapterOperationResult> SetChannelNameAsync(
        string sessionToken,
        string host,
        int channelNo,
        string name,
        CancellationToken cancellationToken)
    {
        _ = host;
        cancellationToken.ThrowIfCancellationRequested();
        var session = GetSession(sessionToken);

        if (channelNo < 1)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "CHANNEL_NOT_FOUND",
                $"通道不存在: {channelNo}",
                "DAHUA_INVALID_CHANNEL"));
        }

        // 该接口只覆盖前 16 个通道，超出范围时明确失败，不冒险走其它配置路径。
        if (channelNo > SetupChannelNameMaxChannels)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VENDOR_NOT_SUPPORTED",
                $"大华 CLIENT_SetupChannelName 仅支持 1-{SetupChannelNameMaxChannels} 通道，无法修改通道 {channelNo}。",
                "DAHUA_CHANNEL_OUT_OF_RANGE"));
        }

        // 先读取全部通道当前名称块，只替换目标通道的名称片段，其余通道原样写回。
        if (!TryReadChannelNameBlocks(session.LoginId, out var currentBlocks, out var nameCount))
        {
            var error = DahuaNative.CLIENT_GetLastError();
            return Task.FromResult(AdapterOperationResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "读取大华通道名称失败。",
                $"DAHUA_0x{error:X8}"));
        }

        var encoding = DetectNameEncoding(currentBlocks, nameCount);
        var nameBytes = encoding.GetBytes(name);
        if (nameBytes.Length == 0 || nameBytes.Length > ChannelNameMaxBytes)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "INVALID_CHANNEL_NAME",
                $"大华通道名称字节长度 {nameBytes.Length} 超出上限（最多 {ChannelNameMaxBytes} 字节）。",
                "DAHUA_NAME_TOO_LONG"));
        }

        var writeBuffer = new byte[SetupChannelNameBufferSize];
        Buffer.BlockCopy(
            currentBlocks,
            0,
            writeBuffer,
            0,
            Math.Min(currentBlocks.Length, writeBuffer.Length));
        var offset = (channelNo - 1) * ChannelNameLength;
        Array.Clear(writeBuffer, offset, ChannelNameLength);
        Buffer.BlockCopy(nameBytes, 0, writeBuffer, offset, nameBytes.Length);

        if (!DahuaNative.CLIENT_SetupChannelName(session.LoginId, writeBuffer, writeBuffer.Length))
        {
            var error = DahuaNative.CLIENT_GetLastError();
            return Task.FromResult(AdapterOperationResult.Fail(
                "VENDOR_OPERATION_FAILED",
                $"大华通道名称写入失败（通道 {channelNo}）。",
                $"DAHUA_0x{error:X8}"));
        }

        if (!TryReadChannelNameBlocks(session.LoginId, out var readBackBlocks, out var readBackCount) ||
            channelNo > readBackCount)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VERIFY_FAILED",
                "回读大华通道名称失败。",
                "DAHUA_READBACK_FAILED"));
        }

        var readBack = DecodeChannelName(
            readBackBlocks.AsSpan((channelNo - 1) * ChannelNameLength, ChannelNameLength));
        if (!string.Equals(readBack, name, StringComparison.Ordinal))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VERIFY_FAILED",
                $"回读大华通道名称不一致：期望 \"{name}\"，实际 \"{readBack ?? string.Empty}\"。",
                "DAHUA_READBACK_MISMATCH"));
        }

        return Task.FromResult(AdapterOperationResult.Ok());
    }

    public Task<AdapterTimeAdjustResult> AdjustTimeAsync(
        string sessionToken,
        string host,
        DateTimeOffset gatewayUtcNow,
        CancellationToken cancellationToken)
    {
        _ = host;
        cancellationToken.ThrowIfCancellationRequested();
        var session = GetSession(sessionToken);

        var utcWall = DeviceTimeMath.TruncateToUtcSecond(gatewayUtcNow);
        var gatewayUtc = new DateTimeOffset(utcWall, TimeSpan.Zero);

        // 写入前先读取设备本地时间（及设备 UTC）；读取失败不得继续写入。
        if (!TryReadDahuaLocalTime(session.LoginId, out var deviceWall, out var deviceUtc, out var readVendorCode))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_OPERATION_FAILED",
                readVendorCode == "DAHUA_TIME_INVALID"
                    ? "读取大华设备时间失败：返回的时间字段无效。"
                    : $"读取大华设备时间失败（{readVendorCode}）。",
                readVendorCode));
        }

        if (deviceUtc is null)
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "读取大华设备 UTC 时间失败，无法确定设备本地时区，已中止校时。",
                "DAHUA_TIMEZONE_UNAVAILABLE"));
        }

        // 设备本地时间与设备 UTC 的差值即设备当前生效的时区偏移（含夏令时）；
        // 四舍五入到 15 分钟消除秒级误差，不读取也不修改时区/夏令时/NTP 配置。
        var localAsUtc = new DateTimeOffset(deviceWall, TimeSpan.Zero);
        var effectiveOffset = DeviceTimeMath.RoundToQuarterHour(localAsUtc - deviceUtc.Value);
        if (effectiveOffset > TimeSpan.FromHours(14) || effectiveOffset < TimeSpan.FromHours(-14))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_OPERATION_FAILED",
                $"推导出的大华设备时区偏移 {effectiveOffset} 超出支持范围，已中止校时。",
                "DAHUA_TIMEZONE_INVALID"));
        }

        var deviceBefore = DeviceTimeMath.AtOffset(deviceWall, effectiveOffset);
        var skew = deviceBefore - gatewayUtc;
        var targetWall = utcWall + effectiveOffset;
        var target = DeviceTimeMath.AtOffset(targetWall, effectiveOffset);

        var writeTime = new DahuaTime
        {
            Year = (uint)targetWall.Year,
            Month = (uint)targetWall.Month,
            Day = (uint)targetWall.Day,
            Hour = (uint)targetWall.Hour,
            Minute = (uint)targetWall.Minute,
            Second = (uint)targetWall.Second
        };
        if (!DahuaNative.CLIENT_SetupDeviceTime(session.LoginId, ref writeTime))
        {
            var error = DahuaNative.CLIENT_GetLastError();
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_OPERATION_FAILED",
                $"写入大华设备时间失败（0x{error:X8}）。",
                $"DAHUA_0x{error:X8}",
                deviceBefore,
                target,
                null,
                skew));
        }

        if (!TryReadDahuaLocalTime(session.LoginId, out var afterWall, out _, out var afterVendorCode))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VERIFY_FAILED",
                "回读大华设备时间失败。",
                afterVendorCode,
                deviceBefore,
                target,
                null,
                skew));
        }

        var deviceAfter = DeviceTimeMath.AtOffset(afterWall, effectiveOffset);
        var deviation = (afterWall - targetWall).Duration();
        if (deviation > TimeSpan.FromSeconds(TimeReadBackToleranceSeconds))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VERIFY_FAILED",
                $"回读大华设备时间与写入目标偏差 {Math.Round(deviation.TotalSeconds)} 秒，超过 {TimeReadBackToleranceSeconds} 秒。",
                "DAHUA_READBACK_MISMATCH",
                deviceBefore,
                target,
                deviceAfter,
                skew));
        }

        return Task.FromResult(AdapterTimeAdjustResult.Ok(deviceBefore, target, deviceAfter, skew));
    }

    /// <summary>
    /// 配置通道录像计划：读取并解析 Record 配置为 CFG_RECORD_INFO，整周替换定时录像掩码（Bit2）
    /// 及对应时间段，保留既有动检/报警等非定时录像掩码及预录、码流等字段；写后回读解析并比较语义。
    /// </summary>
    public Task<AdapterOperationResult> SetRecordScheduleAsync(
        string sessionToken,
        string host,
        int channelNo,
        RecordSchedulePlan plan,
        CancellationToken cancellationToken)
    {
        _ = host;
        cancellationToken.ThrowIfCancellationRequested();
        var session = GetSession(sessionToken);

        if (channelNo < 1)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "CHANNEL_NOT_FOUND",
                $"通道不存在: {channelNo}",
                "DAHUA_INVALID_CHANNEL"));
        }

        // 大华配置通道号从 0 开始，兼容接口通道号从 1 开始。
        var channelId = channelNo - 1;
        var planDays = RecordScheduleRules.GetEffectiveDays(plan);

        var structBuffer = Marshal.AllocHGlobal(RecordConfigStructSize);
        var jsonBuffer = Marshal.AllocHGlobal(DevConfigBufferSize);
        var packetBuffer = Marshal.AllocHGlobal(DevConfigBufferSize);
        try
        {
            if (!TryLoadDahuaRecordConfig(
                    session.LoginId,
                    channelId,
                    jsonBuffer,
                    structBuffer,
                    out var readVendorCode,
                    out var readConfigError))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"读取大华录像计划失败（通道 {channelNo}，配置错误码 {readConfigError}，{readVendorCode}）。",
                    readVendorCode));
            }

            // 先按设备既有配置和请求计划计算每天需要写入的 6 个时间段：
            // 保留原有非定时录像掩码（去除 Bit2），再追加本次请求的定时录像时间段。
            var preserved = new List<DahuaRecordSection>[RecordDaysPerWeek];
            var timed = new List<DahuaRecordSection>[RecordDaysPerWeek];
            for (var day = 0; day < RecordDaysPerWeek; day++)
            {
                preserved[day] = new List<DahuaRecordSection>();
                timed[day] = new List<DahuaRecordSection>();

                for (var slot = 0; slot < RecordTimeSectionsPerDay; slot++)
                {
                    var offset = RecordTimeSectionOffset +
                                 (day * RecordTimeSectionsPerDay + slot) * RecordTimeSectionSize;
                    var mask = unchecked((uint)Marshal.ReadInt32(structBuffer, offset));
                    if (mask == 0)
                    {
                        continue;
                    }

                    var otherMask = mask & ~TimedRecordMask;
                    if (otherMask != 0)
                    {
                        preserved[day].Add(new DahuaRecordSection(
                            otherMask,
                            Marshal.ReadInt32(structBuffer, offset + 4),
                            Marshal.ReadInt32(structBuffer, offset + 8),
                            Marshal.ReadInt32(structBuffer, offset + 12),
                            Marshal.ReadInt32(structBuffer, offset + 16),
                            Marshal.ReadInt32(structBuffer, offset + 20),
                            Marshal.ReadInt32(structBuffer, offset + 24)));
                    }
                }

                if (plan.RecordEnabled)
                {
                    var dayPlan = planDays[day];
                    if (dayPlan.AllDay)
                    {
                        timed[day].Add(new DahuaRecordSection(TimedRecordMask, 0, 0, 0, 24, 0, 0));
                    }
                    else
                    {
                        foreach (var segment in dayPlan.Segments)
                        {
                            timed[day].Add(new DahuaRecordSection(
                                TimedRecordMask,
                                segment.StartMinute / 60,
                                segment.StartMinute % 60,
                                0,
                                segment.EndMinute / 60,
                                segment.EndMinute % 60,
                                0));
                        }
                    }
                }

                if (preserved[day].Count + timed[day].Count > RecordTimeSectionsPerDay)
                {
                    return Task.FromResult(AdapterOperationResult.Fail(
                        "VENDOR_NOT_SUPPORTED",
                        $"大华设备每天最多支持 {RecordTimeSectionsPerDay} 个录像时间段（dayOfWeek={day} 需要 {preserved[day].Count + timed[day].Count} 个，其中 {preserved[day].Count} 个为既有其它录像类型）。",
                        "DAHUA_SEGMENT_LIMIT"));
                }
            }

            Marshal.WriteInt32(structBuffer, RecordChannelOffset, channelId);
            for (var day = 0; day < RecordDaysPerWeek; day++)
            {
                var sections = new List<DahuaRecordSection>(RecordTimeSectionsPerDay);
                sections.AddRange(preserved[day]);
                sections.AddRange(timed[day]);
                for (var slot = 0; slot < RecordTimeSectionsPerDay; slot++)
                {
                    var offset = RecordTimeSectionOffset +
                                 (day * RecordTimeSectionsPerDay + slot) * RecordTimeSectionSize;
                    var section = slot < sections.Count
                        ? sections[slot]
                        : new DahuaRecordSection(0, 0, 0, 0, 0, 0, 0);
                    Marshal.WriteInt32(structBuffer, offset, unchecked((int)section.Mask));
                    Marshal.WriteInt32(structBuffer, offset + 4, section.BeginHour);
                    Marshal.WriteInt32(structBuffer, offset + 8, section.BeginMinute);
                    Marshal.WriteInt32(structBuffer, offset + 12, section.BeginSecond);
                    Marshal.WriteInt32(structBuffer, offset + 16, section.EndHour);
                    Marshal.WriteInt32(structBuffer, offset + 20, section.EndMinute);
                    Marshal.WriteInt32(structBuffer, offset + 24, section.EndSecond);
                }
            }

            Marshal.Copy(ConfigBufferZeros, 0, packetBuffer, DevConfigBufferSize);
            if (!DahuaNative.CLIENT_PacketData(
                    RecordConfigCommand,
                    structBuffer,
                    (uint)RecordConfigStructSize,
                    packetBuffer,
                    (uint)DevConfigBufferSize))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"封装大华录像计划配置失败（通道 {channelNo}）。",
                    "DAHUA_PACKET_CFG"));
            }

            var jsonLength = GetNullTerminatedLength(packetBuffer, DevConfigBufferSize);
            if (jsonLength <= 0)
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    "封装大华录像计划配置结果为空。",
                    "DAHUA_PACKET_CFG"));
            }

            if (!DahuaNative.CLIENT_SetNewDevConfig(
                    session.LoginId,
                    RecordConfigCommand,
                    channelId,
                    packetBuffer,
                    (uint)jsonLength,
                    out var setError,
                    out _,
                    5_000))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"写入大华录像计划失败（通道 {channelNo}，配置错误码 {setError}）。",
                    $"DAHUA_CFG_{setError}"));
            }

            if (!TryLoadDahuaRecordConfig(
                    session.LoginId,
                    channelId,
                    jsonBuffer,
                    structBuffer,
                    out var readBackVendorCode,
                    out var readBackConfigError))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读大华录像计划失败（通道 {channelNo}，配置错误码 {readBackConfigError}，{readBackVendorCode}）。",
                    readBackVendorCode));
            }

            if (!TryParseDahuaRecordSchedule(structBuffer, out var readBack, out var invalidReason))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读大华录像计划数据无效：{invalidReason}。",
                    "DAHUA_RECORDSCHED_INVALID"));
            }

            if (!RecordScheduleRules.AreEquivalent(plan, readBack))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读大华录像计划与请求不一致：期望 {RecordScheduleRules.Describe(plan)}，实际 {RecordScheduleRules.Describe(readBack)}。",
                    "DAHUA_RECORDSCHED_MISMATCH"));
            }

            return Task.FromResult(AdapterOperationResult.Ok());
        }
        finally
        {
            Marshal.FreeHGlobal(structBuffer);
            Marshal.FreeHGlobal(jsonBuffer);
            Marshal.FreeHGlobal(packetBuffer);
        }
    }

    /// <summary>
    /// 优先使用 CLIENT_SnapPictureToFile 同步抓图；失败时回退到远程抓图回调。
    /// SDK 通道号为 0 起，网关通道号为 1 起。
    /// </summary>
    public Task<AdapterSnapshotResult> CaptureSnapshotAsync(
        string sessionToken,
        string host,
        int channelNo,
        CancellationToken cancellationToken)
    {
        _ = host;
        cancellationToken.ThrowIfCancellationRequested();

        if (!_sessions.TryGetValue(sessionToken, out var session))
        {
            return Task.FromResult(AdapterSnapshotResult.Fail(
                "VENDOR_SESSION_NOT_FOUND",
                "The Dahua SDK session no longer exists."));
        }

        var fileResult = TrySnapPictureToFile(session.LoginId, channelNo);
        if (fileResult.Success)
        {
            return Task.FromResult(fileResult);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var callbackResult = TrySnapPictureByCallback(session.LoginId, channelNo, cancellationToken);
        if (callbackResult.Success)
        {
            return Task.FromResult(callbackResult);
        }

        return Task.FromResult(fileResult.Error is not null ? fileResult : callbackResult);
    }

    private AdapterSnapshotResult TrySnapPictureToFile(long loginId, int channelNo)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nvrgw-snap-{Guid.NewGuid():N}.jpg");
        var bufferSize = JpegImage.InitialBufferBytes;
        var picBuffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            var input = new DahuaSnapPicToFileIn
            {
                Size = (uint)Marshal.SizeOf<DahuaSnapPicToFileIn>(),
                Param = CreateSnapParams(channelNo, NextSnapSerial()),
                FilePath = path
            };
            var output = new DahuaSnapPicToFileOut
            {
                Size = (uint)Marshal.SizeOf<DahuaSnapPicToFileOut>(),
                PicBuf = picBuffer,
                PicBufLen = (uint)bufferSize
            };

            if (!DahuaNative.CLIENT_SnapPictureToFile(loginId, ref input, ref output, 15_000))
            {
                var error = DahuaNative.CLIENT_GetLastError();
                return AdapterSnapshotResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"大华通道抓图失败（通道 {channelNo}，错误码 0x{error:X8}）。",
                    $"DAHUA_0x{error:X8}");
            }

            if (output.PicBufRetLen > 0 && output.PicBufRetLen <= (uint)bufferSize)
            {
                var jpeg = new byte[output.PicBufRetLen];
                Marshal.Copy(picBuffer, jpeg, 0, (int)output.PicBufRetLen);
                var fromBuffer = JpegImage.FromBytes(jpeg, "DAHUA");
                if (fromBuffer.Success)
                {
                    return fromBuffer;
                }
            }

            if (File.Exists(path))
            {
                return JpegImage.FromBytes(File.ReadAllBytes(path), "DAHUA");
            }

            return AdapterSnapshotResult.Fail(
                "VENDOR_OPERATION_FAILED",
                $"大华抓图未返回 JPEG 数据（通道 {channelNo}）。",
                "DAHUA_SNAP_EMPTY");
        }
        finally
        {
            Marshal.FreeHGlobal(picBuffer);
            TryDeleteTempFile(path);
        }
    }

    private AdapterSnapshotResult TrySnapPictureByCallback(
        long loginId,
        int channelNo,
        CancellationToken cancellationToken)
    {
        var pending = new DahuaPendingSnap(NextSnapSerial());
        if (!_pendingSnaps.TryAdd(loginId, pending))
        {
            return AdapterSnapshotResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "该大华会话已有抓图正在进行。",
                "DAHUA_SNAP_BUSY");
        }

        try
        {
            var snapParams = CreateSnapParams(channelNo, pending.CmdSerial);
            if (!DahuaNative.CLIENT_SnapPictureEx(loginId, ref snapParams, IntPtr.Zero))
            {
                var error = DahuaNative.CLIENT_GetLastError();
                return AdapterSnapshotResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"大华远程抓图请求失败（通道 {channelNo}，错误码 0x{error:X8}）。",
                    $"DAHUA_0x{error:X8}");
            }

            if (!pending.Done.Wait(TimeSpan.FromSeconds(15), cancellationToken))
            {
                return AdapterSnapshotResult.Fail(
                    "VENDOR_OPERATION_TIMEOUT",
                    $"大华远程抓图等待超时（通道 {channelNo}）。",
                    "DAHUA_SNAP_TIMEOUT");
            }

            return JpegImage.FromBytes(pending.JpegBytes, "DAHUA");
        }
        finally
        {
            _pendingSnaps.TryRemove(loginId, out _);
            pending.Done.Dispose();
        }
    }

    private static DahuaSnapParams CreateSnapParams(int channelNo, uint cmdSerial)
        => new()
        {
            Channel = (uint)Math.Max(0, channelNo - 1),
            Quality = 6,
            ImageSize = 2,
            Mode = 0,
            InterSnap = 0,
            CmdSerial = cmdSerial,
            Reserved = new uint[4]
        };

    private uint NextSnapSerial()
        => (uint)(Interlocked.Increment(ref _snapSerial) & 0xFFFF);

    private void OnSnapReceived(
        long loginId,
        IntPtr buffer,
        uint revLen,
        uint encodeType,
        uint cmdSerial,
        IntPtr user)
    {
        _ = user;
        if (!_pendingSnaps.TryGetValue(loginId, out var pending))
        {
            return;
        }

        if (pending.CmdSerial != 0 && cmdSerial != 0 && pending.CmdSerial != cmdSerial)
        {
            return;
        }

        // 回调缓冲只在本次调用期间有效，必须立即复制；EncodeType 10 表示 JPEG。
        if (buffer != IntPtr.Zero && revLen > 0 && revLen <= (uint)JpegImage.MaxBufferBytes &&
            (encodeType == 10 || encodeType == 0))
        {
            var jpeg = new byte[revLen];
            Marshal.Copy(buffer, jpeg, 0, (int)revLen);
            pending.JpegBytes = jpeg;
        }

        pending.Done.Set();
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static bool TryLoadDahuaRecordConfig(
        long loginId,
        int channelId,
        IntPtr jsonBuffer,
        IntPtr structBuffer,
        out string vendorCode,
        out int configError)
    {
        vendorCode = string.Empty;
        configError = 0;
        for (var offset = 0; offset < RecordConfigStructSize; offset += 4)
        {
            Marshal.WriteInt32(structBuffer, offset, 0);
        }

        Marshal.WriteByte(jsonBuffer, 0, 0);
        if (!DahuaNative.CLIENT_GetNewDevConfig(
                loginId,
                RecordConfigCommand,
                channelId,
                jsonBuffer,
                (uint)DevConfigBufferSize,
                out var error,
                5_000,
                IntPtr.Zero))
        {
            configError = error;
            var lastError = DahuaNative.CLIENT_GetLastError();
            vendorCode = error != 0 ? $"DAHUA_CFG_{error}" : $"DAHUA_0x{lastError:X8}";
            return false;
        }

        if (!DahuaNative.CLIENT_ParseData(
                RecordConfigCommand,
                jsonBuffer,
                structBuffer,
                (uint)RecordConfigStructSize,
                IntPtr.Zero))
        {
            vendorCode = "DAHUA_PARSE_CFG";
            return false;
        }

        return true;
    }

    private static bool TryParseDahuaRecordSchedule(
        IntPtr structBuffer,
        out RecordSchedulePlan plan,
        out string? invalidReason)
    {
        plan = RecordScheduleRules.CreateEmpty();
        invalidReason = null;
        var days = new RecordScheduleDay[RecordDaysPerWeek];
        var anyTimed = false;
        for (var day = 0; day < RecordDaysPerWeek; day++)
        {
            var segments = new List<RecordScheduleSegment>();
            for (var slot = 0; slot < RecordTimeSectionsPerDay; slot++)
            {
                var offset = RecordTimeSectionOffset +
                             (day * RecordTimeSectionsPerDay + slot) * RecordTimeSectionSize;
                var mask = unchecked((uint)Marshal.ReadInt32(structBuffer, offset));
                if ((mask & TimedRecordMask) == 0)
                {
                    continue;
                }

                var beginHour = Marshal.ReadInt32(structBuffer, offset + 4);
                var beginMinute = Marshal.ReadInt32(structBuffer, offset + 8);
                var beginSecond = Marshal.ReadInt32(structBuffer, offset + 12);
                var endHour = Marshal.ReadInt32(structBuffer, offset + 16);
                var endMinute = Marshal.ReadInt32(structBuffer, offset + 20);
                var endSecond = Marshal.ReadInt32(structBuffer, offset + 24);
                if (beginHour == 0 && beginMinute == 0 && beginSecond == 0 &&
                    endHour == 0 && endMinute == 0 && endSecond == 0)
                {
                    continue;
                }

                if (!TryParseDahuaTime(beginHour, beginMinute, beginSecond, out var begin) ||
                    !TryParseDahuaTime(endHour, endMinute, endSecond, out var end) ||
                    end <= begin)
                {
                    invalidReason =
                        $"dayOfWeek={day} 的第 {slot + 1} 个时间段无效（{beginHour}:{beginMinute}:{beginSecond}-{endHour}:{endMinute}:{endSecond}）";
                    return false;
                }

                segments.Add(new RecordScheduleSegment(begin, end));
                anyTimed = true;
            }

            days[day] = new RecordScheduleDay(false, segments.ToArray());
        }

        plan = new RecordSchedulePlan(anyTimed, days);
        return true;
    }

    private static bool TryParseDahuaTime(int hour, int minute, int second, out int minuteOfDay)
    {
        minuteOfDay = 0;
        if (second != 0 || minute < 0 || minute > 59)
        {
            return false;
        }

        if (hour == 24)
        {
            if (minute != 0)
            {
                return false;
            }

            minuteOfDay = RecordScheduleRules.MinutesPerDay;
            return true;
        }

        if (hour < 0 || hour > 23)
        {
            return false;
        }

        minuteOfDay = hour * 60 + minute;
        return true;
    }

    private static int GetNullTerminatedLength(IntPtr buffer, int maxLength)
    {
        var length = 0;
        while (length < maxLength && Marshal.ReadByte(buffer, length) != 0)
        {
            length++;
        }

        return length;
    }

    public void Dispose()
    {
        lock (_initializationLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var session in _sessions.Values)
            {
                DahuaNative.CLIENT_Logout(session.LoginId);
            }

            _sessions.Clear();
            _sessionsByLoginId.Clear();
            if (_initialized)
            {
                DahuaNative.CLIENT_Cleanup();
            }
        }
    }

    private void EnsureInitialized()
    {
        lock (_initializationLock)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(DahuaNvrAdapter));
            }

            if (_initialized)
            {
                return;
            }

            if (!DahuaNative.CLIENT_Init(_disconnectCallback, IntPtr.Zero))
            {
                throw new InvalidOperationException(
                    $"CLIENT_Init failed with error 0x{DahuaNative.CLIENT_GetLastError():X8}.");
            }

            DahuaNative.CLIENT_SetConnectTime(5_000, 1);
            DahuaNative.CLIENT_SetAutoReconnect(_reconnectCallback, IntPtr.Zero);
            DahuaNative.CLIENT_SetSnapRevCallBack(_snapRevCallback, IntPtr.Zero);
            _initialized = true;
        }
    }

    private (string?[] Names, int Count) ReadChannelNames(long loginId)
    {
        var names = new string?[MaxChannelNameCount];
        if (!TryReadChannelNameBlocks(loginId, out var blocks, out var count))
        {
            _logger.LogDebug(
                "Dahua channel name query failed with 0x{Error:X8}",
                DahuaNative.CLIENT_GetLastError());
            return (names, 0);
        }

        for (var index = 0; index < count; index++)
        {
            names[index] = DecodeChannelName(blocks.AsSpan(index * ChannelNameLength, ChannelNameLength));
        }

        return (names, count);
    }

    private static bool TryReadChannelNameBlocks(long loginId, out byte[] blocks, out int count)
    {
        blocks = new byte[MaxChannelNameCount * ChannelNameLength];
        count = 0;
        if (!DahuaNative.CLIENT_QueryChannelName(loginId, blocks, blocks.Length, ref count, 3_000))
        {
            count = 0;
            return false;
        }

        count = Math.Clamp(count, 0, MaxChannelNameCount);
        return true;
    }

    /// <summary>
    /// 从现有名称判断设备使用 UTF-8 还是 GBK：只有出现非 ASCII 且所有名称都是合法 UTF-8
    /// 时才按 UTF-8 编码写入，其余情况沿用国内设备常见的 GBK；待实机确认。
    /// </summary>
    private static Encoding DetectNameEncoding(byte[] blocks, int count)
    {
        var strictUtf8 = new UTF8Encoding(false, true);
        var hasNonAscii = false;
        var allStrictUtf8 = true;

        for (var index = 0; index < count; index++)
        {
            var block = blocks.AsSpan(index * ChannelNameLength, ChannelNameLength);
            var length = block.IndexOf((byte)0);
            if (length < 0)
            {
                length = block.Length;
            }

            var content = block[..length];
            foreach (var value in content)
            {
                if (value >= 0x80)
                {
                    hasNonAscii = true;
                    break;
                }
            }

            try
            {
                _ = strictUtf8.GetCharCount(content);
            }
            catch (DecoderFallbackException)
            {
                allStrictUtf8 = false;
            }
        }

        return hasNonAscii && allStrictUtf8
            ? Encoding.UTF8
            : Encoding.GetEncoding(936);
    }

    private Dictionary<int, int>? TryReadCameraStates(long loginId, int channelCount)
    {
        var inputBuffer = Marshal.AllocHGlobal(CameraStateInputSize);
        var outputBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<DahuaCameraStateQueryOutput>());
        var stateBuffer = Marshal.AllocHGlobal(channelCount * CameraStateSize);
        try
        {
            // NET_IN_GET_CAMERA_STATEINFO { dwSize; bGetAllFlag; nValidNum; nChannels[1024] }
            for (var offset = 0; offset < CameraStateInputSize; offset += 4)
            {
                Marshal.WriteInt32(inputBuffer, offset, 0);
            }

            Marshal.WriteInt32(inputBuffer, 0, CameraStateInputSize);
            Marshal.WriteInt32(inputBuffer, 4, 1);

            for (var offset = 0; offset < channelCount * CameraStateSize; offset += 4)
            {
                Marshal.WriteInt32(stateBuffer, offset, 0);
            }

            // NET_OUT_GET_CAMERA_STATEINFO { dwSize; nValidNum; nMaxNum; pCameraStateInfo }
            var output = new DahuaCameraStateQueryOutput
            {
                Size = Marshal.SizeOf<DahuaCameraStateQueryOutput>(),
                ValidCount = 0,
                MaxCount = channelCount,
                States = stateBuffer
            };
            Marshal.StructureToPtr(output, outputBuffer, false);

            if (!DahuaNative.CLIENT_QueryDevInfo(
                    loginId,
                    CameraStateQueryType,
                    inputBuffer,
                    outputBuffer,
                    IntPtr.Zero,
                    3_000))
            {
                _logger.LogDebug(
                    "Dahua camera state query unavailable with 0x{Error:X8}",
                    DahuaNative.CLIENT_GetLastError());
                return null;
            }

            output = Marshal.PtrToStructure<DahuaCameraStateQueryOutput>(outputBuffer);
            var validCount = Math.Clamp(output.ValidCount, 0, channelCount);
            var states = new Dictionary<int, int>(validCount);
            for (var index = 0; index < validCount; index++)
            {
                var offset = index * CameraStateSize;
                var channelId = Marshal.ReadInt32(stateBuffer, offset);
                var connectionState = Marshal.ReadInt32(stateBuffer, offset + 4);
                states.TryAdd(channelId, connectionState);
            }

            return states;
        }
        finally
        {
            Marshal.FreeHGlobal(inputBuffer);
            Marshal.FreeHGlobal(outputBuffer);
            Marshal.FreeHGlobal(stateBuffer);
        }
    }

    private bool? ReadDeviceOnline(long loginId)
    {
        var buffer = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(buffer, 0, 0);
            var returnedLength = 0;
            if (!DahuaNative.CLIENT_QueryDevState(
                    loginId,
                    DeviceOnlineState,
                    buffer,
                    4,
                    ref returnedLength,
                    3_000))
            {
                _logger.LogDebug(
                    "Dahua device online query failed with 0x{Error:X8}",
                    DahuaNative.CLIENT_GetLastError());
                return null;
            }

            return Marshal.ReadInt32(buffer) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (bool? Online, SignalStatus SignalStatus, string VendorStatus) MapCameraState(int? state)
        => state switch
        {
            1 => (false, SignalStatus.Unknown, "DAHUA_CONNECTING"),
            2 => (true, SignalStatus.Normal, "DAHUA_CONNECTED"),
            3 => (false, SignalStatus.Offline, "DAHUA_UNCONNECT"),
            4 => (false, SignalStatus.Offline, "DAHUA_EMPTY"),
            5 => (false, SignalStatus.Disabled, "DAHUA_DISABLE"),
            _ => (null, SignalStatus.Unknown, "DAHUA_CHANNEL_STATE_UNKNOWN")
        };

    private static string? DecodeChannelName(ReadOnlySpan<byte> block)
    {
        var length = block.IndexOf((byte)0);
        if (length < 0)
        {
            length = block.Length;
        }

        if (length == 0)
        {
            return null;
        }

        var bytes = block[..length].ToArray();
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            text = Encoding.GetEncoding(936).GetString(bytes);
        }

        text = text.Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// 读取大华设备本地时间；同时尽量取得设备 UTC（来自 NET_TIME_EX.dwUTC 或
    /// CLIENT_QueryDeviceUTC），用于推导设备时区偏移。
    /// </summary>
    private static bool TryReadDahuaLocalTime(
        long loginId,
        out DateTime localTime,
        out DateTimeOffset? deviceUtc,
        out string vendorCode)
    {
        localTime = default;
        deviceUtc = null;
        vendorCode = string.Empty;

        var timeEx = new DahuaTimeEx();
        if (DahuaNative.CLIENT_QueryDeviceTimeEx(loginId, ref timeEx, 3_000))
        {
            if (!TryMakeDateTime(
                    timeEx.Year, timeEx.Month, timeEx.Day,
                    timeEx.Hour, timeEx.Minute, timeEx.Second,
                    out localTime))
            {
                vendorCode = "DAHUA_TIME_INVALID";
                return false;
            }

            if (timeEx.Utc != 0)
            {
                deviceUtc = FromUnixSeconds(timeEx.Utc);
            }
        }
        else
        {
            var time = new DahuaTime();
            if (!DahuaNative.CLIENT_QueryDeviceTime(loginId, ref time, 3_000))
            {
                vendorCode = $"DAHUA_0x{DahuaNative.CLIENT_GetLastError():X8}";
                return false;
            }

            if (!TryMakeDateTime(
                    time.Year, time.Month, time.Day,
                    time.Hour, time.Minute, time.Second,
                    out localTime))
            {
                vendorCode = "DAHUA_TIME_INVALID";
                return false;
            }
        }

        if (deviceUtc is null)
        {
            var utcTime = new DahuaUtcTime();
            if (DahuaNative.CLIENT_QueryDeviceUTC(loginId, ref utcTime, 3_000))
            {
                if (utcTime.Utc != 0)
                {
                    deviceUtc = FromUnixSeconds(utcTime.Utc);
                }
                else if (utcTime.UtcEx is > 0 and <= uint.MaxValue)
                {
                    deviceUtc = FromUnixSeconds((uint)utcTime.UtcEx);
                }
            }
        }

        return true;
    }

    private static DateTimeOffset FromUnixSeconds(uint seconds)
        => DateTimeOffset.FromUnixTimeSeconds(seconds);

    private static bool TryMakeDateTime(
        uint year,
        uint month,
        uint day,
        uint hour,
        uint minute,
        uint second,
        out DateTime value)
    {
        value = default;
        var y = (long)year;
        if (y is < 1970 or > 2100 ||
            month is < 1 or > 12 ||
            hour > 23 ||
            minute > 59 ||
            second > 59 ||
            day < 1 ||
            day > DateTime.DaysInMonth((int)y, (int)month))
        {
            return false;
        }

        value = new DateTime((int)y, (int)month, (int)day, (int)hour, (int)minute, (int)second, DateTimeKind.Unspecified);
        return true;
    }

    private DahuaSession GetSession(string sessionToken)
    {
        if (_sessions.TryGetValue(sessionToken, out var session))
        {
            return session;
        }

        throw new GatewayException(
            409,
            "VENDOR_SESSION_NOT_FOUND",
            "The Dahua SDK session no longer exists.");
    }

    private void OnDisconnected(long loginId, IntPtr deviceIp, int port, IntPtr user)
    {
        _ = deviceIp;
        _ = port;
        _ = user;
        if (!_sessionsByLoginId.TryGetValue(loginId, out var session))
        {
            return;
        }

        session.Connected = false;
        ConnectionStateChanged?.Invoke(new AdapterConnectionNotification(
            session.Token,
            false,
            "DAHUA_DISCONNECTED"));
    }

    private void OnReconnected(long loginId, IntPtr deviceIp, int port, IntPtr user)
    {
        _ = deviceIp;
        _ = port;
        _ = user;
        if (!_sessionsByLoginId.TryGetValue(loginId, out var session))
        {
            return;
        }

        session.Connected = true;
        ConnectionStateChanged?.Invoke(new AdapterConnectionNotification(
            session.Token,
            true,
            "DAHUA_RECONNECTED"));
    }

    private static AdapterLoginResult LoginFailed(int loginError, uint lastError)
    {
        var authenticationFailed = loginError is 1 or 2 or 5 or 6;
        return new AdapterLoginResult(
            false,
            authenticationFailed,
            null,
            new ConnectionError(
                authenticationFailed
                    ? "CONNECTION_AUTHENTICATION_FAILED"
                    : "VENDOR_OPERATION_FAILED",
                authenticationFailed
                    ? "Dahua rejected the supplied credentials."
                    : "Dahua login failed.",
                $"DAHUA_LOGIN_{loginError}_0x{lastError:X8}"));
    }

    private static AdapterLoginResult SdkUnavailable(Exception exception)
        => new(
            false,
            false,
            null,
            new ConnectionError(
                "VENDOR_SDK_UNAVAILABLE",
                $"Dahua SDK could not be loaded: {exception.GetType().Name}."));

    private static bool IsSdkLoadException(Exception exception)
        => exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or PlatformNotSupportedException;

    private sealed class DahuaSession
    {
        public DahuaSession(string token, long loginId, int channelCount)
        {
            Token = token;
            LoginId = loginId;
            ChannelCount = channelCount;
        }

        public string Token { get; }
        public long LoginId { get; }
        public int ChannelCount { get; }
        public volatile bool Connected = true;
    }

    private sealed class DahuaPendingSnap
    {
        public DahuaPendingSnap(uint cmdSerial)
        {
            CmdSerial = cmdSerial;
        }

        public uint CmdSerial { get; }
        public byte[]? JpegBytes { get; set; }
        public ManualResetEventSlim Done { get; } = new(false);
    }
}

internal enum DahuaLoginMode
{
    Tcp = 0
}

internal static class DahuaNative
{
    // 使用逻辑名称，由 NativeSdkLibraryResolver 按当前操作系统选择 DLL 或 SO。
    private const string Library = NativeSdkLibraryResolver.Dahua;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void DisconnectCallback(long loginId, IntPtr deviceIp, int port, IntPtr user);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void ReconnectCallback(long loginId, IntPtr deviceIp, int port, IntPtr user);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void SnapRevCallback(
        long loginId,
        IntPtr buffer,
        uint revLen,
        uint encodeType,
        uint cmdSerial,
        IntPtr user);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_Init(DisconnectCallback callback, IntPtr user);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern void CLIENT_Cleanup();

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern void CLIENT_SetAutoReconnect(ReconnectCallback callback, IntPtr user);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern void CLIENT_SetConnectTime(int waitMilliseconds, int retryCount);

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    internal static extern long CLIENT_LoginEx2(
        string host,
        ushort port,
        string username,
        string password,
        DahuaLoginMode loginMode,
        IntPtr capabilityParameter,
        ref DahuaDeviceInfoEx deviceInfo,
        ref int error);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_Logout(long loginId);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern uint CLIENT_GetLastError();

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_QueryChannelName(
        long loginId,
        byte[] channelNames,
        int maxLength,
        ref int channelCount,
        int waitMilliseconds);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_SetupChannelName(
        long loginId,
        byte[] channelNames,
        int bufferLength);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_QueryDevInfo(
        long loginId,
        int queryType,
        IntPtr inBuffer,
        IntPtr outBuffer,
        IntPtr reserved,
        int waitMilliseconds);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_QueryDevState(
        long loginId,
        int stateType,
        IntPtr buffer,
        int bufferSize,
        ref int returnedLength,
        int waitMilliseconds);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_QueryDeviceTime(
        long loginId,
        ref DahuaTime deviceTime,
        int waitMilliseconds);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_SetupDeviceTime(
        long loginId,
        ref DahuaTime deviceTime);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_QueryDeviceTimeEx(
        long loginId,
        ref DahuaTimeEx deviceTime,
        int waitMilliseconds);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_QueryDeviceUTC(
        long loginId,
        ref DahuaUtcTime deviceTime,
        int waitMilliseconds);

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_GetNewDevConfig(
        long loginId,
        string command,
        int channelId,
        IntPtr outBuffer,
        uint outBufferSize,
        out int error,
        int waitMilliseconds,
        IntPtr reserved);

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_SetNewDevConfig(
        long loginId,
        string command,
        int channelId,
        IntPtr inBuffer,
        uint inBufferSize,
        out int error,
        out int restart,
        int waitMilliseconds);

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_ParseData(
        string command,
        IntPtr inBuffer,
        IntPtr outBuffer,
        uint outBufferSize,
        IntPtr reserved);

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_PacketData(
        string command,
        IntPtr inBuffer,
        uint inBufferSize,
        IntPtr outBuffer,
        uint outBufferSize);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern void CLIENT_SetSnapRevCallBack(SnapRevCallback callback, IntPtr user);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_SnapPictureEx(
        long loginId,
        ref DahuaSnapParams snapParams,
        IntPtr reserved);

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CLIENT_SnapPictureToFile(
        long loginId,
        ref DahuaSnapPicToFileIn inParam,
        ref DahuaSnapPicToFileOut outParam,
        int waitMilliseconds);
}

[StructLayout(LayoutKind.Sequential)]
internal struct DahuaSnapParams
{
    public uint Channel;
    public uint Quality;
    public uint ImageSize;
    public uint Mode;
    public uint InterSnap;
    public uint CmdSerial;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
    public uint[] Reserved;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
internal struct DahuaSnapPicToFileIn
{
    public uint Size;
    public DahuaSnapParams Param;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
    public string FilePath;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DahuaSnapPicToFileOut
{
    public uint Size;
    public IntPtr PicBuf;
    public uint PicBufLen;
    public uint PicBufRetLen;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DahuaDeviceInfoEx
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
    public byte[] SerialNumber;
    public int AlarmInputCount;
    public int AlarmOutputCount;
    public int DiskCount;
    public int DeviceType;
    public int ChannelCount;
    public byte LoginTimeLimit;
    public byte RemainingLoginAttempts;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
    public byte[] Reserved1;
    public int LockRemainingSeconds;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
    public byte[] Reserved2;

    public static DahuaDeviceInfoEx Create()
        => new()
        {
            SerialNumber = new byte[48],
            Reserved1 = new byte[2],
            Reserved2 = new byte[24]
        };
}

/// <summary>NET_OUT_GET_CAMERA_STATEINFO：dwSize、nValidNum、nMaxNum、pCameraStateInfo。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DahuaCameraStateQueryOutput
{
    public int Size;
    public int ValidCount;
    public int MaxCount;
    public IntPtr States;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DahuaTime
{
    public uint Year;
    public uint Month;
    public uint Day;
    public uint Hour;
    public uint Minute;
    public uint Second;
}

/// <summary>NET_TIME_EX：年月日时分秒、毫秒、dwUTC（获取时 0 无效，下发无效）、保留。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DahuaTimeEx
{
    public uint Year;
    public uint Month;
    public uint Day;
    public uint Hour;
    public uint Minute;
    public uint Second;
    public uint Millisecond;
    public uint Utc;
    public uint Reserved;
}

/// <summary>NET_UTCTIME：utc 秒、容差、64 位扩展 UTC 秒。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DahuaUtcTime
{
    public uint Utc;
    public uint Tolerance;
    public ulong UtcEx;
}
