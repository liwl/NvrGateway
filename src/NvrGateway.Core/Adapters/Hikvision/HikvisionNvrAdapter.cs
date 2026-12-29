using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 海康 HCNetSDK 的最小接入层：只负责登录、保活、断线回调和通道状态，
/// 不创建预览句柄，也不接收任何视频码流。
/// </summary>
public sealed class HikvisionNvrAdapter : INvrAdapter, IDisposable
{
    private const uint GetIpParaCfgV40 = 1062;
    private const uint GetPicCfgV30 = 1002;
    private const uint SetPicCfgV30 = 1003;
    private const int MaxChannelsPerGroup = 64;
    private const int PicCfgV30Size = 7752;
    private const int PicCfgNameOffset = 4;
    private const int PicCfgNameLength = 32;
    // sChanName 为定长字段，需预留结尾 0，实际名称最多 31 字节。
    private const int PicCfgNameMaxBytes = PicCfgNameLength - 1;
    private const int LoginInfoBufferSize = 512;
    private const int DeviceInfoBufferSize = 1024;
    private const int DeviceInfoCharsetOffset = 88;
    // 时间相关配置命令与结构尺寸（HCNetSDK）。
    private const uint GetTimeCfg = 118;
    private const uint SetTimeCfg = 119;
    private const uint GetZoneAndDst = 128;
    private const uint GetNtpCfg = 224;
    private const uint SetTimeCorrect = 432;
    private const uint SoftHardwareAbility = 0x001; // DEVICE_SOFTHARDWARE_ABILITY(BasicCapability)
    private const int InvalidChannel = -1;          // 0xFFFFFFFF：命令不需要通道号
    private const int TimeCfgSize = 24;             // NET_DVR_TIME：6 × DWORD
    private const int NtpParaSize = 80;             // NET_DVR_NTPPARA：64+2+1+1+1+1+2+8
    private const int ZoneAndDstSize = 68;          // NET_DVR_ZONEANDDST：8+12+4+1+3+20+20
    private const int NtpTimeDifferenceHoursOffset = 67;
    private const int NtpTimeDifferenceMinutesOffset = 68;
    private const int AbilityBufferSize = 64 * 1024;
    private const int TimeReadBackToleranceSeconds = 5;
    // 录像计划相关配置命令与 NET_DVR_RECORD_V30 结构布局（HCNetSDK）。
    private const uint GetRecordCfgV30 = 1004;
    private const uint SetRecordCfgV30 = 1005;
    private const int RecordCfgV30Size = 508;
    private const int RecordCfgMaxDays = 7;
    private const int RecordCfgMaxSegmentsPerDay = 8;
    private const int RecordCfgDayOffset = 8;
    private const int RecordCfgDaySize = 4;
    private const int RecordCfgSchedOffset = 36;
    private const int RecordCfgSchedSize = 8;
    private const int RecordCfgManageOffset = 504;

    // 网关统一模型 0=周日..6=周六；海康 NET_DVR_RECORD_V30 的 struRecAllDay / struRecordSched
    // 下标为 0=周一..6=周日（实机核对：写下标 0 在 NVR 界面显示周一）。写入与回读均需映射。
    private static int HikDayIndex(int apiDay) => (apiDay + 6) % 7;
    private static int ApiDayIndex(int hikDay) => (hikDay + 1) % 7;

    private readonly ConcurrentDictionary<string, HikSession> _sessions = new();
    private readonly ConcurrentDictionary<int, HikSession> _sessionsByUserId = new();
    private readonly object _initializationLock = new();
    private readonly ILogger<HikvisionNvrAdapter> _logger;
    private readonly HikNative.ExceptionCallback _exceptionCallback;
    private bool _initialized;
    private bool _disposed;

    static HikvisionNvrAdapter()
    {
        // 海康设备返回的通道名称多为 GBK/GB2312，.NET 6 需要显式注册代码页提供程序。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public HikvisionNvrAdapter(ILogger<HikvisionNvrAdapter> logger)
    {
        _logger = logger;
        NativeSdkLibraryResolver.EnsureRegistered();
        // 委托必须由托管对象长期持有，否则 GC 后原生 SDK 回调会访问无效地址。
        _exceptionCallback = OnSdkException;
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

            // 使用 V40 同步登录：V40 登录结构体前缀与 V30 一致，但支持新固件要求的登录版本协商，
            // 老版本 SDK 登录新摄像机（固件 5.x 及以上）会返回 HIK_155。
            var loginInfoBuffer = Marshal.AllocHGlobal(LoginInfoBufferSize);
            var deviceInfoBuffer = Marshal.AllocHGlobal(DeviceInfoBufferSize);
            try
            {
                ZeroMemory(loginInfoBuffer, LoginInfoBufferSize);
                ZeroMemory(deviceInfoBuffer, DeviceInfoBufferSize);

                WriteFixedString(loginInfoBuffer, 0, request.Host, 129);
                Marshal.WriteInt16(loginInfoBuffer, 130, checked((short)request.Port));
                WriteFixedString(loginInfoBuffer, 132, request.Username, 64);
                WriteFixedString(loginInfoBuffer, 196, request.Password, 64);

                var userId = HikNative.NET_DVR_Login_V40(loginInfoBuffer, deviceInfoBuffer);
                if (userId < 0)
                {
                    var error = HikNative.NET_DVR_GetLastError();
                    return Task.FromResult(LoginFailed(error));
                }

                var deviceInfo = Marshal.PtrToStructure<HikDeviceInfoV30>(deviceInfoBuffer);
                var charset = Marshal.ReadByte(deviceInfoBuffer, DeviceInfoCharsetOffset);
                var token = Guid.NewGuid().ToString("N");
                var session = new HikSession(token, userId, deviceInfo, ResolveNameEncoding(charset));
                _sessions[token] = session;
                _sessionsByUserId[userId] = session;

                return Task.FromResult(new AdapterLoginResult(true, false, token, null));
            }
            finally
            {
                Marshal.FreeHGlobal(loginInfoBuffer);
                Marshal.FreeHGlobal(deviceInfoBuffer);
            }
        }
        catch (Exception exception) when (IsSdkLoadException(exception))
        {
            _logger.LogError(exception, "Failed to load Hikvision HCNetSDK");
            return Task.FromResult(SdkUnavailable(exception));
        }
    }

    public Task LogoutAsync(string sessionToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_sessions.TryRemove(sessionToken, out var session))
        {
            _sessionsByUserId.TryRemove(session.UserId, out _);
            HikNative.NET_DVR_Logout_V30(session.UserId);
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
            return Task.FromResult(SessionMissingProbe());
        }

        if (!session.Connected)
        {
            return Task.FromResult(new AdapterProbeResult(
                false,
                new ConnectionError(
                    "VENDOR_CONNECTION_LOST",
                    "Hikvision SDK reported that the device connection was lost.",
                    session.LastVendorCode)));
        }

        // 工作状态查询只交换少量控制数据，用于确认登录长连接仍然有效。
        var workState = HikWorkState.Create();
        var online = HikNative.NET_DVR_GetDVRWorkState(session.UserId, ref workState);
        if (online)
        {
            return Task.FromResult(new AdapterProbeResult(true, null));
        }

        var error = HikNative.NET_DVR_GetLastError();
        return Task.FromResult(new AdapterProbeResult(
            false,
            VendorOperationError("Hikvision health probe failed.", error)));
    }

    public Task<IReadOnlyList<NvrChannelStatus>> GetChannelsAsync(
        string sessionToken,
        string host,
        CancellationToken cancellationToken)
    {
        _ = host;
        cancellationToken.ThrowIfCancellationRequested();
        var session = GetSession(sessionToken);
        var channels = new List<NvrChannelStatus>();

        AddAnalogChannels(session, channels);
        AddDigitalChannels(session, channels);

        return Task.FromResult<IReadOnlyList<NvrChannelStatus>>(
            channels
                .GroupBy(channel => channel.ChannelNo)
                .Select(group => group.Last())
                .OrderBy(channel => channel.ChannelNo)
                .ToArray());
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

        if (!_sessions.TryGetValue(sessionToken, out var session))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VENDOR_SESSION_NOT_FOUND",
                "The Hikvision SDK session no longer exists."));
        }

        var nameBytes = session.NameEncoding.GetBytes(name);
        if (nameBytes.Length == 0 || nameBytes.Length > PicCfgNameMaxBytes)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "INVALID_CHANNEL_NAME",
                $"海康通道名称字节长度 {nameBytes.Length} 超出上限（最多 {PicCfgNameMaxBytes} 字节）。",
                "HIK_NAME_TOO_LONG"));
        }

        var configSize = PicCfgV30Size;
        var configBuffer = Marshal.AllocHGlobal(configSize);
        try
        {
            // 先读取完整图像参数配置，只覆盖 sChanName 字段，其余字段原样写回。
            ZeroMemory(configBuffer, configSize);
            Marshal.WriteInt32(configBuffer, configSize);
            uint bytesReturned = 0;
            if (!HikNative.NET_DVR_GetDVRConfig(
                    session.UserId,
                    GetPicCfgV30,
                    channelNo,
                    configBuffer,
                    (uint)configSize,
                    ref bytesReturned))
            {
                var error = HikNative.NET_DVR_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"读取海康通道配置失败（通道 {channelNo}）。",
                    $"HIK_{error}"));
            }

            Marshal.WriteInt32(configBuffer, configSize);
            ZeroMemory(IntPtr.Add(configBuffer, PicCfgNameOffset), PicCfgNameLength);
            Marshal.Copy(nameBytes, 0, IntPtr.Add(configBuffer, PicCfgNameOffset), nameBytes.Length);

            if (!HikNative.NET_DVR_SetDVRConfig(
                    session.UserId,
                    SetPicCfgV30,
                    channelNo,
                    configBuffer,
                    (uint)configSize))
            {
                var error = HikNative.NET_DVR_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"海康通道名称写入失败（通道 {channelNo}）。",
                    $"HIK_{error}"));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(configBuffer);
        }

        // 写入后回读校验，不一致时不报告成功。
        var readBack = ReadChannelName(session, channelNo);
        if (!string.Equals(readBack, name, StringComparison.Ordinal))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VERIFY_FAILED",
                $"回读海康通道名称不一致：期望 \"{name}\"，实际 \"{readBack ?? string.Empty}\"。",
                "HIK_READBACK_MISMATCH"));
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

        if (!_sessions.TryGetValue(sessionToken, out var session))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_SESSION_NOT_FOUND",
                "The Hikvision SDK session no longer exists."));
        }

        var utcWall = DeviceTimeMath.TruncateToUtcSecond(gatewayUtcNow);
        var gatewayUtc = new DateTimeOffset(utcWall, TimeSpan.Zero);

        // 写入前先读取设备当前本地时间；读取失败不得继续写入。
        if (!TryReadLocalTime(session.UserId, out var deviceWall, out var readError))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_OPERATION_FAILED",
                readError == 0
                    ? "读取海康设备时间失败：返回的时间字段无效。"
                    : $"读取海康设备时间失败（错误码 {readError}）。",
                readError == 0 ? "HIK_TIME_INVALID" : $"HIK_{readError}"));
        }

        // 只读取时区与夏令时配置用于换算，不向设备写入任何时区、夏令时或 NTP 参数。
        if (!TryReadTimeZone(session.UserId, out var standardOffset, out var dst, out var zoneError))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_OPERATION_FAILED",
                zoneError == 0
                    ? "读取海康设备时区配置失败：时区字段无效。"
                    : $"读取海康设备时区配置失败（错误码 {zoneError}）。",
                zoneError == 0 ? "HIK_TIMEZONE_INVALID" : $"HIK_{zoneError}"));
        }

        var standardLocalNow = utcWall + standardOffset;
        var dstActive = IsDstActive(standardLocalNow, dst);
        var effectiveOffset = dstActive
            ? standardOffset.Add(TimeSpan.FromMinutes(dst.BiasMinutes))
            : standardOffset;
        if (effectiveOffset > TimeSpan.FromHours(14) || effectiveOffset < TimeSpan.FromHours(-14))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VENDOR_NOT_SUPPORTED",
                $"海康设备时区偏移 {effectiveOffset} 超出支持范围。",
                "HIK_TIMEZONE_OUT_OF_RANGE"));
        }

        var deviceBefore = DeviceTimeMath.AtOffset(deviceWall, effectiveOffset);
        var skew = deviceBefore - gatewayUtc;
        var targetWall = utcWall + effectiveOffset;
        var target = DeviceTimeMath.AtOffset(targetWall, effectiveOffset);

        var write = WriteLocalTime(session, targetWall);
        if (!write.Success)
        {
            var error = write.Error;
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                error?.Code ?? "VENDOR_OPERATION_FAILED",
                error?.Message ?? "写入海康设备时间失败。",
                error?.VendorCode,
                deviceBefore,
                target,
                null,
                skew));
        }

        if (!TryReadLocalTime(session.UserId, out var afterWall, out var afterError))
        {
            return Task.FromResult(AdapterTimeAdjustResult.Fail(
                "VERIFY_FAILED",
                "回读海康设备时间失败。",
                afterError == 0 ? "HIK_TIME_INVALID" : $"HIK_{afterError}",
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
                $"回读海康设备时间与写入目标偏差 {Math.Round(deviation.TotalSeconds)} 秒，超过 {TimeReadBackToleranceSeconds} 秒。",
                "HIK_READBACK_MISMATCH",
                deviceBefore,
                target,
                deviceAfter,
                skew));
        }

        return Task.FromResult(AdapterTimeAdjustResult.Ok(deviceBefore, target, deviceAfter, skew));
    }

    /// <summary>
    /// 配置通道录像计划：读取 NET_DVR_RECORD_V30，整周替换录像开关、全天标记与时间段字段，
    /// 保留录像延时/预录/码流等其它字段；写入后回读解析并与请求语义比较。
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

        if (!_sessions.TryGetValue(sessionToken, out var session))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VENDOR_SESSION_NOT_FOUND",
                "The Hikvision SDK session no longer exists."));
        }

        var planDays = RecordScheduleRules.GetEffectiveDays(plan);
        for (var day = 0; day < RecordCfgMaxDays; day++)
        {
            if (!planDays[day].AllDay && planDays[day].Segments.Count > RecordCfgMaxSegmentsPerDay)
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_NOT_SUPPORTED",
                    $"海康设备每天最多支持 {RecordCfgMaxSegmentsPerDay} 个录像时间段（dayOfWeek={day} 提交 {planDays[day].Segments.Count} 段）。",
                    "HIK_SEGMENT_LIMIT"));
            }
        }

        var configBuffer = Marshal.AllocHGlobal(RecordCfgV30Size);
        try
        {
            ZeroMemory(configBuffer, RecordCfgV30Size);
            Marshal.WriteInt32(configBuffer, 0, RecordCfgV30Size);
            uint bytesReturned = 0;
            if (!HikNative.NET_DVR_GetDVRConfig(
                    session.UserId,
                    GetRecordCfgV30,
                    channelNo,
                    configBuffer,
                    (uint)RecordCfgV30Size,
                    ref bytesReturned))
            {
                var error = HikNative.NET_DVR_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"读取海康录像计划失败（通道 {channelNo}，错误码 {error}）。",
                    $"HIK_{error}"));
            }

            // 只覆盖录像开关、录像调度与计划字段；录像延时、预录、码流、冗余、锁定等字段保留原值。
            Marshal.WriteInt32(configBuffer, 4, plan.RecordEnabled ? 1 : 0);
            // 录像调度 0=启用，确保计划录像实际生效。
            Marshal.WriteByte(configBuffer, RecordCfgManageOffset, 0);
            ZeroMemory(
                IntPtr.Add(configBuffer, RecordCfgDayOffset),
                RecordCfgMaxDays * RecordCfgDaySize +
                RecordCfgMaxDays * RecordCfgMaxSegmentsPerDay * RecordCfgSchedSize);

            if (plan.RecordEnabled)
            {
                for (var day = 0; day < RecordCfgMaxDays; day++)
                {
                    var dayPlan = planDays[day];
                    var hikDay = HikDayIndex(day);
                    if (dayPlan.AllDay)
                    {
                        var dayOffset = RecordCfgDayOffset + hikDay * RecordCfgDaySize;
                        Marshal.WriteInt16(configBuffer, dayOffset, 1);
                        Marshal.WriteByte(configBuffer, dayOffset + 2, 0);
                        continue;
                    }

                    for (var slot = 0; slot < dayPlan.Segments.Count; slot++)
                    {
                        var segment = dayPlan.Segments[slot];
                        var offset = RecordCfgSchedOffset +
                                     (hikDay * RecordCfgMaxSegmentsPerDay + slot) * RecordCfgSchedSize;
                        Marshal.WriteByte(configBuffer, offset, (byte)(segment.StartMinute / 60));
                        Marshal.WriteByte(configBuffer, offset + 1, (byte)(segment.StartMinute % 60));
                        Marshal.WriteByte(configBuffer, offset + 2, (byte)(segment.EndMinute / 60));
                        Marshal.WriteByte(configBuffer, offset + 3, (byte)(segment.EndMinute % 60));
                        Marshal.WriteByte(configBuffer, offset + 4, 0);
                    }
                }
            }

            if (!HikNative.NET_DVR_SetDVRConfig(
                    session.UserId,
                    SetRecordCfgV30,
                    channelNo,
                    configBuffer,
                    (uint)RecordCfgV30Size))
            {
                var error = HikNative.NET_DVR_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"写入海康录像计划失败（通道 {channelNo}，错误码 {error}）。",
                    $"HIK_{error}"));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(configBuffer);
        }

        // 写入后回读并解析为语义计划，确认与请求一致。
        var readBackBuffer = Marshal.AllocHGlobal(RecordCfgV30Size);
        try
        {
            ZeroMemory(readBackBuffer, RecordCfgV30Size);
            Marshal.WriteInt32(readBackBuffer, 0, RecordCfgV30Size);
            uint bytesReturned = 0;
            if (!HikNative.NET_DVR_GetDVRConfig(
                    session.UserId,
                    GetRecordCfgV30,
                    channelNo,
                    readBackBuffer,
                    (uint)RecordCfgV30Size,
                    ref bytesReturned))
            {
                var error = HikNative.NET_DVR_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读海康录像计划失败（错误码 {error}）。",
                    $"HIK_{error}"));
            }

            if (!TryParseRecordSchedule(readBackBuffer, out var readBack, out var invalidReason))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读海康录像计划数据无效：{invalidReason}。",
                    "HIK_RECORDSCHED_INVALID"));
            }

            if (!RecordScheduleRules.AreEquivalent(plan, readBack))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读海康录像计划与请求不一致：期望 {RecordScheduleRules.Describe(plan)}，实际 {RecordScheduleRules.Describe(readBack)}。",
                    "HIK_RECORDSCHED_MISMATCH"));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(readBackBuffer);
        }

        return Task.FromResult(AdapterOperationResult.Ok());
    }

    /// <summary>
    /// 使用 NET_DVR_CaptureJPEGPicture_NEW 抓取主码流 JPEG，写入内存缓冲，不落盘、不启动预览。
    /// 分辨率使用 0xff（当前码流），画质为最好。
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
                "The Hikvision SDK session no longer exists."));
        }

        var jpegPara = new HikJpegPara { PicSize = 0xFF, PicQuality = 0 };
        var bufferSize = JpegImage.InitialBufferBytes;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var buffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                uint sizeReturned = 0;
                if (HikNative.NET_DVR_CaptureJPEGPicture_NEW(
                        session.UserId,
                        channelNo,
                        ref jpegPara,
                        buffer,
                        (uint)bufferSize,
                        ref sizeReturned))
                {
                    if (sizeReturned == 0 || sizeReturned > (uint)bufferSize)
                    {
                        return Task.FromResult(AdapterSnapshotResult.Fail(
                            "VENDOR_OPERATION_FAILED",
                            $"海康抓图返回长度无效（通道 {channelNo}）。",
                            "HIK_SNAP_INVALID_SIZE"));
                    }

                    var jpeg = new byte[sizeReturned];
                    Marshal.Copy(buffer, jpeg, 0, (int)sizeReturned);
                    return Task.FromResult(JpegImage.FromBytes(jpeg, "HIK"));
                }

                var error = HikNative.NET_DVR_GetLastError();
                if (error == 43 && bufferSize < JpegImage.MaxBufferBytes)
                {
                    bufferSize = Math.Min(bufferSize * 2, JpegImage.MaxBufferBytes);
                    continue;
                }

                return Task.FromResult(AdapterSnapshotResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"海康通道抓图失败（通道 {channelNo}，错误码 {error}）。",
                    $"HIK_{error}"));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static bool TryParseRecordSchedule(
        IntPtr buffer,
        out RecordSchedulePlan plan,
        out string? invalidReason)
    {
        plan = RecordScheduleRules.CreateEmpty();
        invalidReason = null;

        var recordEnabled = Marshal.ReadInt32(buffer, 4) != 0;
        var recordManage = Marshal.ReadByte(buffer, RecordCfgManageOffset);
        var enabled = recordEnabled && recordManage == 0;
        var days = new RecordScheduleDay[RecordCfgMaxDays];
        for (var hikDay = 0; hikDay < RecordCfgMaxDays; hikDay++)
        {
            var day = ApiDayIndex(hikDay);
            var dayOffset = RecordCfgDayOffset + hikDay * RecordCfgDaySize;
            var allDayRecord = Marshal.ReadInt16(buffer, dayOffset);
            var allDayType = Marshal.ReadByte(buffer, dayOffset + 2);
            if (allDayRecord != 0 && allDayType == 0)
            {
                days[day] = new RecordScheduleDay(true, Array.Empty<RecordScheduleSegment>());
                continue;
            }

            var segments = new List<RecordScheduleSegment>();
            for (var slot = 0; slot < RecordCfgMaxSegmentsPerDay; slot++)
            {
                var offset = RecordCfgSchedOffset +
                             (hikDay * RecordCfgMaxSegmentsPerDay + slot) * RecordCfgSchedSize;
                var startHour = Marshal.ReadByte(buffer, offset);
                var startMinute = Marshal.ReadByte(buffer, offset + 1);
                var stopHour = Marshal.ReadByte(buffer, offset + 2);
                var stopMinute = Marshal.ReadByte(buffer, offset + 3);
                var recordType = Marshal.ReadByte(buffer, offset + 4);
                if (recordType != 0)
                {
                    continue;
                }

                if (startHour == 0 && startMinute == 0 && stopHour == 0 && stopMinute == 0)
                {
                    continue;
                }

                if (startHour > 23 || startMinute > 59 || stopMinute > 59 ||
                    stopHour > 24 || (stopHour == 24 && stopMinute != 0))
                {
                    invalidReason =
                        $"dayOfWeek={day} 的第 {slot + 1} 个时间段无效（{startHour}:{startMinute}-{stopHour}:{stopMinute}）";
                    return false;
                }

                var start = startHour * 60 + startMinute;
                var stop = stopHour * 60 + stopMinute;
                if (stop <= start)
                {
                    invalidReason =
                        $"dayOfWeek={day} 的第 {slot + 1} 个时间段起止无效（{startHour}:{startMinute}-{stopHour}:{stopMinute}）";
                    return false;
                }

                segments.Add(new RecordScheduleSegment(start, stop));
            }

            days[day] = new RecordScheduleDay(false, segments.ToArray());
        }

        plan = new RecordSchedulePlan(enabled, days);
        return true;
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
                HikNative.NET_DVR_Logout_V30(session.UserId);
            }

            _sessions.Clear();
            _sessionsByUserId.Clear();

            if (_initialized)
            {
                HikNative.NET_DVR_SetExceptionCallBack_V30(
                    0,
                    IntPtr.Zero,
                    null,
                    IntPtr.Zero);
                HikNative.NET_DVR_Cleanup();
            }
        }
    }

    private void EnsureInitialized()
    {
        lock (_initializationLock)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(HikvisionNvrAdapter));
            }
            if (_initialized)
            {
                return;
            }

            if (!HikNative.NET_DVR_Init())
            {
                throw new InvalidOperationException(
                    $"NET_DVR_Init failed with error {HikNative.NET_DVR_GetLastError()}.");
            }

            // 控制登录超时和 SDK 内部重连，避免一个不可达设备长期占住连接工作线程。
            HikNative.NET_DVR_SetConnectTime(5_000, 1);
            HikNative.NET_DVR_SetReconnect(10_000, true);
            HikNative.NET_DVR_SetExceptionCallBack_V30(
                0,
                IntPtr.Zero,
                _exceptionCallback,
                IntPtr.Zero);
            _initialized = true;
        }
    }

    private void AddAnalogChannels(HikSession session, ICollection<NvrChannelStatus> channels)
    {
        var analogCount = session.DeviceInfo.AnalogChannelCount;
        if (analogCount == 0)
        {
            return;
        }

        var workState = HikWorkState.Create();
        if (!HikNative.NET_DVR_GetDVRWorkState(session.UserId, ref workState))
        {
            var error = HikNative.NET_DVR_GetLastError();
            throw VendorException("Hikvision analog channel query failed.", error);
        }

        var observedAt = DateTimeOffset.UtcNow;
        var availableCount = Math.Min(analogCount, workState.ChannelStates.Length);
        for (var index = 0; index < availableCount; index++)
        {
            var channelNo = session.DeviceInfo.AnalogStartChannel + index;
            var state = workState.ChannelStates[index];
            var online = state.SignalState == 0 && state.HardwareState == 0;
            channels.Add(new NvrChannelStatus(
                channelNo,
                ReadChannelName(session, channelNo),
                online,
                online ? SignalStatus.Normal : SignalStatus.VideoLoss,
                $"HIK_SIGNAL_{state.SignalState}_HARDWARE_{state.HardwareState}",
                observedAt));
        }
    }

    private void AddDigitalChannels(HikSession session, ICollection<NvrChannelStatus> channels)
    {
        var digitalCount = session.DeviceInfo.DigitalChannelCount;
        if (digitalCount == 0)
        {
            return;
        }

        var groupIndex = 0;
        var readAnyGroup = false;

        while (true)
        {
            var configSize = Marshal.SizeOf<HikIpParaCfgV40>();
            var configBuffer = Marshal.AllocHGlobal(configSize);
            try
            {
                // 输出结构仍要求 dwSize。其余区域清零，防止 SDK 读取未初始化字段。
                Marshal.Copy(new byte[configSize], 0, configBuffer, configSize);
                Marshal.WriteInt32(configBuffer, configSize);
                uint bytesReturned = 0;

                if (!HikNative.NET_DVR_GetDVRConfig(
                        session.UserId,
                        GetIpParaCfgV40,
                        groupIndex,
                        configBuffer,
                        (uint)configSize,
                        ref bytesReturned))
                {
                    if (!readAnyGroup)
                    {
                        var error = HikNative.NET_DVR_GetLastError();
                        throw VendorException("Hikvision digital channel query failed.", error);
                    }

                    break;
                }

                readAnyGroup = true;
                var config = Marshal.PtrToStructure<HikIpParaCfgV40>(configBuffer);
                var groupChannelCount = Math.Min(
                    MaxChannelsPerGroup,
                    Math.Max(0, digitalCount - (groupIndex * MaxChannelsPerGroup)));
                var observedAt = DateTimeOffset.UtcNow;

                for (var index = 0; index < groupChannelCount; index++)
                {
                    var stream = config.StreamModes[index];
                    var enabled = stream.StreamData is { Length: > 0 } && stream.StreamData[0] == 1;
                    var channelNo = checked((int)config.DigitalStartChannel) +
                                    (groupIndex * MaxChannelsPerGroup) +
                                    index;

                    channels.Add(new NvrChannelStatus(
                        channelNo,
                        ReadChannelName(session, channelNo),
                        enabled,
                        enabled ? SignalStatus.Normal : SignalStatus.Offline,
                        enabled ? "HIK_IP_CHANNEL_ENABLED" : "HIK_IP_CHANNEL_DISABLED_OR_OFFLINE",
                        observedAt));
                }

                groupIndex++;
                if (groupIndex >= Math.Max(1, config.GroupCount) ||
                    groupIndex * MaxChannelsPerGroup >= digitalCount)
                {
                    break;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(configBuffer);
            }
        }
    }

    /// <summary>
    /// 读取单个通道的图像参数配置并提取通道名称。名称只用于展示，读取失败不影响通道状态。
    /// </summary>
    private string? ReadChannelName(HikSession session, int channelNo)
    {
        var configSize = PicCfgV30Size;
        var configBuffer = Marshal.AllocHGlobal(configSize);
        try
        {
            ZeroMemory(configBuffer, configSize);
            Marshal.WriteInt32(configBuffer, configSize);
            uint bytesReturned = 0;

            if (!HikNative.NET_DVR_GetDVRConfig(
                    session.UserId,
                    GetPicCfgV30,
                    channelNo,
                    configBuffer,
                    (uint)configSize,
                    ref bytesReturned))
            {
                return null;
            }

            var nameBytes = new byte[PicCfgNameLength];
            Marshal.Copy(IntPtr.Add(configBuffer, PicCfgNameOffset), nameBytes, 0, PicCfgNameLength);
            var terminator = Array.IndexOf(nameBytes, (byte)0);
            var length = terminator < 0 ? nameBytes.Length : terminator;
            if (length == 0)
            {
                return null;
            }

            var name = session.NameEncoding.GetString(nameBytes, 0, length).Trim();
            return name.Length == 0 ? null : name;
        }
        finally
        {
            Marshal.FreeHGlobal(configBuffer);
        }
    }

    private static bool TryReadLocalTime(int userId, out DateTime localTime, out uint error)
    {
        localTime = default;
        var buffer = Marshal.AllocHGlobal(TimeCfgSize);
        try
        {
            ZeroMemory(buffer, TimeCfgSize);
            uint bytesReturned = 0;
            if (!HikNative.NET_DVR_GetDVRConfig(
                    userId,
                    GetTimeCfg,
                    InvalidChannel,
                    buffer,
                    (uint)TimeCfgSize,
                    ref bytesReturned))
            {
                error = HikNative.NET_DVR_GetLastError();
                return false;
            }

            error = 0;
            return TryParseTime(buffer, out localTime);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryParseTime(IntPtr buffer, out DateTime value)
    {
        value = default;
        var year = Marshal.ReadInt32(buffer, 0);
        var month = Marshal.ReadInt32(buffer, 4);
        var day = Marshal.ReadInt32(buffer, 8);
        var hour = Marshal.ReadInt32(buffer, 12);
        var minute = Marshal.ReadInt32(buffer, 16);
        var second = Marshal.ReadInt32(buffer, 20);
        if (year is < 1970 or > 2100 ||
            month is < 1 or > 12 ||
            hour is < 0 or > 23 ||
            minute is < 0 or > 59 ||
            second is < 0 or > 59 ||
            day < 1 ||
            day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        value = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        return true;
    }

    private static bool TryReadTimeZone(
        int userId,
        out TimeSpan standardOffset,
        out HikDstRule dst,
        out uint error)
    {
        standardOffset = TimeSpan.Zero;
        dst = default;
        error = 0;

        var ntpBuffer = Marshal.AllocHGlobal(NtpParaSize);
        try
        {
            ZeroMemory(ntpBuffer, NtpParaSize);
            uint bytesReturned = 0;
            if (!HikNative.NET_DVR_GetDVRConfig(
                    userId,
                    GetNtpCfg,
                    InvalidChannel,
                    ntpBuffer,
                    (uint)NtpParaSize,
                    ref bytesReturned))
            {
                error = HikNative.NET_DVR_GetLastError();
                return false;
            }

            int hours = unchecked((sbyte)Marshal.ReadByte(ntpBuffer, NtpTimeDifferenceHoursOffset));
            int minutes = unchecked((sbyte)Marshal.ReadByte(ntpBuffer, NtpTimeDifferenceMinutesOffset));
            var absMinutes = minutes < 0 ? -minutes : minutes;
            if (hours is < -12 or > 13 || (absMinutes != 0 && absMinutes != 30 && absMinutes != 45))
            {
                error = 0;
                return false;
            }

            // 西区设备可能把分钟存为正数（如 GMT-03:30 记为 -3 与 30），统一按西区负偏移换算。
            var totalMinutes = (hours * 60) + (hours < 0 && minutes > 0 ? -minutes : minutes);
            standardOffset = TimeSpan.FromMinutes(totalMinutes);
        }
        finally
        {
            Marshal.FreeHGlobal(ntpBuffer);
        }

        var zoneBuffer = Marshal.AllocHGlobal(ZoneAndDstSize);
        try
        {
            ZeroMemory(zoneBuffer, ZoneAndDstSize);
            uint bytesReturned = 0;
            if (!HikNative.NET_DVR_GetDVRConfig(
                    userId,
                    GetZoneAndDst,
                    InvalidChannel,
                    zoneBuffer,
                    (uint)ZoneAndDstSize,
                    ref bytesReturned))
            {
                // 老设备不支持读取夏令时配置时按未启用处理，绝不写入时区/夏令时配置。
                dst = default;
                return true;
            }

            var enabled = Marshal.ReadInt32(zoneBuffer, 20) != 0;
            var bias = Marshal.ReadByte(zoneBuffer, 24);
            dst = new HikDstRule(
                enabled && bias is 30 or 60 or 90 or 120,
                bias,
                Marshal.ReadInt32(zoneBuffer, 28),
                Marshal.ReadInt32(zoneBuffer, 32),
                Marshal.ReadInt32(zoneBuffer, 36),
                Marshal.ReadInt32(zoneBuffer, 40),
                Marshal.ReadInt32(zoneBuffer, 44),
                Marshal.ReadInt32(zoneBuffer, 48),
                Marshal.ReadInt32(zoneBuffer, 52),
                Marshal.ReadInt32(zoneBuffer, 56),
                Marshal.ReadInt32(zoneBuffer, 60),
                Marshal.ReadInt32(zoneBuffer, 64));
        }
        finally
        {
            Marshal.FreeHGlobal(zoneBuffer);
        }

        return true;
    }

    private static bool IsDstActive(DateTime standardLocalNow, HikDstRule rule)
    {
        if (!rule.Enabled)
        {
            return false;
        }

        if (rule.BeginMonth is < 0 or > 11 ||
            rule.EndMonth is < 0 or > 11 ||
            rule.BeginWeekNo is < 0 or > 4 ||
            rule.EndWeekNo is < 0 or > 4 ||
            rule.BeginWeekDate is < 0 or > 6 ||
            rule.EndWeekDate is < 0 or > 6)
        {
            return false;
        }

        var begin = DeviceTimeMath.ResolveMonthlyPoint(
            standardLocalNow.Year,
            rule.BeginMonth + 1,
            rule.BeginWeekNo,
            rule.BeginWeekDate,
            rule.BeginHour,
            rule.BeginMinute);
        var end = DeviceTimeMath.ResolveMonthlyPoint(
            standardLocalNow.Year,
            rule.EndMonth + 1,
            rule.EndWeekNo,
            rule.EndWeekDate,
            rule.EndHour,
            rule.EndMinute);
        return DeviceTimeMath.IsWithinWindow(standardLocalNow, begin, end);
    }

    private static AdapterOperationResult WriteLocalTime(HikSession session, DateTime targetWall)
    {
        var buffer = Marshal.AllocHGlobal(TimeCfgSize);
        try
        {
            ZeroMemory(buffer, TimeCfgSize);
            Marshal.WriteInt32(buffer, 0, targetWall.Year);
            Marshal.WriteInt32(buffer, 4, targetWall.Month);
            Marshal.WriteInt32(buffer, 8, targetWall.Day);
            Marshal.WriteInt32(buffer, 12, targetWall.Hour);
            Marshal.WriteInt32(buffer, 16, targetWall.Minute);
            Marshal.WriteInt32(buffer, 20, targetWall.Second);

            var ability = QueryTimeCorrectAbility(session.UserId);
            var isCamera = IsIpCamera(session.DeviceInfo);
            if (ability != false)
            {
                // 网络摄像机用 SET_TIMECFG 校时会禁用 NTP，优先使用只校时的 SET_TIMECORRECT。
                if (HikNative.NET_DVR_SetDVRConfig(
                        session.UserId,
                        SetTimeCorrect,
                        InvalidChannel,
                        buffer,
                        (uint)TimeCfgSize))
                {
                    return AdapterOperationResult.Ok();
                }

                var correctError = HikNative.NET_DVR_GetLastError();
                if (isCamera)
                {
                    return AdapterOperationResult.Fail(
                        "VENDOR_OPERATION_FAILED",
                        $"海康网络摄像机校时失败（错误码 {correctError}），未使用会关闭 NTP 的 NET_DVR_SET_TIMECFG。",
                        $"HIK_{correctError}");
                }
            }
            else if (isCamera)
            {
                return AdapterOperationResult.Fail(
                    "VENDOR_NOT_SUPPORTED",
                    "海康网络摄像机不支持 NET_DVR_SET_TIMECORRECT，无法在不修改 NTP 配置的前提下校时。",
                    "HIK_TIME_CORRECT_UNSUPPORTED");
            }

            if (HikNative.NET_DVR_SetDVRConfig(
                    session.UserId,
                    SetTimeCfg,
                    InvalidChannel,
                    buffer,
                    (uint)TimeCfgSize))
            {
                return AdapterOperationResult.Ok();
            }

            var error = HikNative.NET_DVR_GetLastError();
            return AdapterOperationResult.Fail(
                "VENDOR_OPERATION_FAILED",
                $"写入海康设备时间失败（错误码 {error}）。",
                $"HIK_{error}");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>查询软硬件能力集 XML 中的 isSupportTimeCorrect；查询失败返回 null。</summary>
    private static bool? QueryTimeCorrectAbility(int userId)
    {
        var buffer = Marshal.AllocHGlobal(AbilityBufferSize);
        try
        {
            ZeroMemory(buffer, AbilityBufferSize);
            if (!HikNative.NET_DVR_GetDeviceAbility(
                    userId,
                    SoftHardwareAbility,
                    IntPtr.Zero,
                    0,
                    buffer,
                    AbilityBufferSize))
            {
                return null;
            }

            var xml = Marshal.PtrToStringAnsi(buffer) ?? string.Empty;
            var match = Regex.Match(
                xml,
                @"<isSupportTimeCorrect>\s*([^<]+?)\s*</isSupportTimeCorrect>",
                RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return false;
            }

            var value = match.Groups[1].Value.Trim();
            return value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool IsIpCamera(HikDeviceInfoV30 deviceInfo)
    {
        // wDevType 中网络摄像机（IPC、快球、鱼眼、智能 IPC 等）的常见型号段；
        // 仅用于决定是否允许退回会关闭 NTP 的 SET_TIMECFG，待实机核对。
        var type = deviceInfo.DeviceTypeCode;
        return type is (>= 30 and <= 52) or (>= 1001 and <= 1015) or (>= 1110 and <= 1115) or 1211;
    }

    private static void ZeroMemory(IntPtr buffer, int size)
    {
        var zeros = new byte[size];
        Marshal.Copy(zeros, 0, buffer, size);
    }

    private static void WriteFixedString(IntPtr buffer, int offset, string value, int maxLength)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var length = Math.Min(bytes.Length, maxLength - 1);
        if (length > 0)
        {
            Marshal.Copy(bytes, 0, IntPtr.Add(buffer, offset), length);
        }
    }

    private static Encoding ResolveNameEncoding(byte charset)
        => charset switch
        {
            // 6=UTF-8；3=Big5；4=Shift_JIS；5=EUC-KR；0/1/2 及其它老设备默认按 GBK 解码。
            6 => Encoding.UTF8,
            3 => Encoding.GetEncoding(950),
            4 => Encoding.GetEncoding(932),
            5 => Encoding.GetEncoding(949),
            _ => Encoding.GetEncoding(936)
        };

    private HikSession GetSession(string sessionToken)
    {
        if (_sessions.TryGetValue(sessionToken, out var session))
        {
            return session;
        }

        throw new GatewayException(
            409,
            "VENDOR_SESSION_NOT_FOUND",
            "The Hikvision SDK session no longer exists.");
    }

    private void OnSdkException(uint exceptionType, int userId, int handle, IntPtr user)
    {
        _ = handle;
        _ = user;

        if (!_sessionsByUserId.TryGetValue(userId, out var session))
        {
            return;
        }

        // 0x8000 是登录交互/心跳异常。没有拉流，因此其它预览、回放异常不属于本服务连接。
        if (exceptionType != 0x8000)
        {
            return;
        }

        session.Connected = false;
        session.LastVendorCode = $"HIK_0x{exceptionType:X}";
        ConnectionStateChanged?.Invoke(new AdapterConnectionNotification(
            session.Token,
            false,
            session.LastVendorCode));
    }

    private static AdapterLoginResult LoginFailed(uint error)
    {
        var authenticationFailed = error is 1 or 2 or 153;
        var message = error switch
        {
            1 or 2 or 153 => "Hikvision rejected the supplied credentials.",
            7 => "Hikvision device is unreachable.",
            155 => "Hikvision SDK version is too low for this device.",
            _ => "Hikvision login failed."
        };

        return new AdapterLoginResult(
            false,
            authenticationFailed,
            null,
            new ConnectionError(
                authenticationFailed
                    ? "CONNECTION_AUTHENTICATION_FAILED"
                    : "VENDOR_OPERATION_FAILED",
                message,
                $"HIK_{error}"));
    }

    private static AdapterLoginResult SdkUnavailable(Exception exception)
        => new(
            false,
            false,
            null,
            new ConnectionError(
                "VENDOR_SDK_UNAVAILABLE",
                $"Hikvision SDK could not be loaded: {exception.GetType().Name}."));

    private static bool IsSdkLoadException(Exception exception)
        => exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or PlatformNotSupportedException;

    private static AdapterProbeResult SessionMissingProbe()
        => new(
            false,
            new ConnectionError(
                "VENDOR_SESSION_NOT_FOUND",
                "The Hikvision SDK session no longer exists."));

    private static ConnectionError VendorOperationError(string message, uint error)
        => new("VENDOR_OPERATION_FAILED", message, $"HIK_{error}");

    private static GatewayException VendorException(string message, uint error)
        => new(502, "VENDOR_OPERATION_FAILED", message, new { vendorCode = $"HIK_{error}" });

    private sealed class HikSession
    {
        public HikSession(string token, int userId, HikDeviceInfoV30 deviceInfo, Encoding nameEncoding)
        {
            Token = token;
            UserId = userId;
            DeviceInfo = deviceInfo;
            NameEncoding = nameEncoding;
        }

        public string Token { get; }
        public int UserId { get; }
        public HikDeviceInfoV30 DeviceInfo { get; }
        public Encoding NameEncoding { get; }
        public volatile bool Connected = true;
        public string? LastVendorCode;
    }
}

internal static class HikNative
{
    // 使用逻辑名称，由 NativeSdkLibraryResolver 按当前操作系统选择 DLL 或 SO。
    private const string Library = NativeSdkLibraryResolver.Hikvision;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void ExceptionCallback(uint exceptionType, int userId, int handle, IntPtr user);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_Init();

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_Cleanup();

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern int NET_DVR_Login_V40(
        IntPtr loginInfo,
        IntPtr deviceInfo);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_Logout_V30(int userId);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern uint NET_DVR_GetLastError();

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_SetConnectTime(uint waitMilliseconds, uint retryCount);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_SetReconnect(uint intervalMilliseconds, [MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_SetExceptionCallBack_V30(
        uint message,
        IntPtr window,
        ExceptionCallback? callback,
        IntPtr user);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_GetDVRConfig(
        int userId,
        uint command,
        int channel,
        IntPtr outputBuffer,
        uint outputBufferSize,
        ref uint bytesReturned);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_SetDVRConfig(
        int userId,
        uint command,
        int channel,
        IntPtr inputBuffer,
        uint inputBufferSize);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_GetDVRWorkState(
        int userId,
        ref HikWorkState workState);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_GetDeviceAbility(
        int userId,
        uint abilityType,
        IntPtr inBuffer,
        uint inLength,
        IntPtr outBuffer,
        uint outLength);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NET_DVR_CaptureJPEGPicture_NEW(
        int userId,
        int channel,
        ref HikJpegPara jpegPara,
        IntPtr jpegPicBuffer,
        uint picSize,
        ref uint sizeReturned);
}

[StructLayout(LayoutKind.Sequential)]
internal struct HikJpegPara
{
    public ushort PicSize;
    public ushort PicQuality;
}

/// <summary>NET_DVR_ZONEANDDST + NET_DVR_TIMEPOINT 解析出的夏令时规则（月份 0 基）。</summary>
internal readonly record struct HikDstRule(
    bool Enabled,
    int BiasMinutes,
    int BeginMonth,
    int BeginWeekNo,
    int BeginWeekDate,
    int BeginHour,
    int BeginMinute,
    int EndMonth,
    int EndWeekNo,
    int EndWeekDate,
    int EndHour,
    int EndMinute);

[StructLayout(LayoutKind.Sequential)]
internal struct HikDeviceInfoV30
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
    public byte[] SerialNumber;
    public byte AlarmInputCount;
    public byte AlarmOutputCount;
    public byte DiskCount;
    public byte DeviceType;
    public byte AnalogChannelCount;
    public byte AnalogStartChannel;
    public byte AudioChannelCount;
    public byte IpChannelCountLow;
    public byte ZeroChannelCount;
    public byte MainProtocol;
    public byte SubProtocol;
    public byte Support;
    public byte Support1;
    public byte Support2;
    public ushort DeviceTypeCode;
    public byte Support3;
    public byte MultiStreamProtocol;
    public byte DigitalStartChannel;
    public byte DigitalTalkStartChannel;
    public byte IpChannelCountHigh;
    public byte Support4;
    public byte LanguageType;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 9)]
    public byte[] Reserved;

    public int DigitalChannelCount => IpChannelCountLow + (IpChannelCountHigh << 8);

    public static HikDeviceInfoV30 Create()
        => new()
        {
            SerialNumber = new byte[48],
            Reserved = new byte[9]
        };
}

[StructLayout(LayoutKind.Sequential)]
internal struct HikIpAddress
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
    public string Ipv4;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
    public byte[] Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HikIpDeviceInfoV31
{
    public byte Enabled;
    public byte ProtocolType;
    public byte QuickAddEnabled;
    public byte Reserved1;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
    public byte[] Username;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
    public byte[] Password;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
    public byte[] Domain;
    public HikIpAddress IpAddress;
    public ushort Port;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)]
    public byte[] Reserved2;
}

[StructLayout(LayoutKind.Explicit, Size = 492)]
internal struct HikStreamUnion
{
    [FieldOffset(0)]
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 492)]
    public byte[] Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HikStreamMode
{
    public byte GetStreamType;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
    public byte[] Reserved;
    public HikStreamUnion StreamUnion;

    public byte[] StreamData => StreamUnion.Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HikIpParaCfgV40
{
    public uint Size;
    public uint GroupCount;
    public uint AnalogChannelCount;
    public uint DigitalChannelCount;
    public uint DigitalStartChannel;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
    public byte[] AnalogChannelEnabled;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
    public HikIpDeviceInfoV31[] IpDevices;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
    public HikStreamMode[] StreamModes;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 20)]
    public byte[] Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HikDiskState
{
    public uint Volume;
    public uint FreeSpace;
    public uint State;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HikChannelState
{
    public byte RecordState;
    public byte SignalState;
    public byte HardwareState;
    public byte Reserved;
    public uint BitRate;
    public uint LinkCount;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
    public uint[] ClientAddresses;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HikWorkState
{
    public uint DeviceState;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
    public HikDiskState[] DiskStates;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
    public HikChannelState[] ChannelStates;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
    public byte[] AlarmInputStates;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
    public byte[] AlarmOutputStates;
    public uint LocalDisplayState;

    public static HikWorkState Create()
    {
        var channels = new HikChannelState[16];
        for (var index = 0; index < channels.Length; index++)
        {
            channels[index].ClientAddresses = new uint[6];
        }

        return new HikWorkState
        {
            DiskStates = new HikDiskState[16],
            ChannelStates = channels,
            AlarmInputStates = new byte[16],
            AlarmOutputStates = new byte[4]
        };
    }
}
