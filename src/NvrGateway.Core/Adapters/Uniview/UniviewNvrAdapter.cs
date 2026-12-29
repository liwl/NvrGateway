using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 宇视 NetDEVSDK 接入层，仅调用设备登录和视频通道详情接口，不启动实况预览。
/// </summary>
public sealed class UniviewNvrAdapter : INvrAdapter, IDisposable
{
    // NETDEV_CHN_INFO_S { UINT32 udwChannelID; CHAR szChnName[256]; BYTE byRes[128]; }
    private const int UniviewModifyChnInfoNameOffset = 4;
    private const int UniviewModifyChnInfoBufferSize = 4 + 256 + 128;
    // 回读结构 NETDEV_VIDEO_CHL_DETAIL_INFO_S 的名称字段为 64 字节，预留结尾 0 后最多 63 字节。
    private const int UniviewChannelNameMaxBytes = 63;
    // NETDEV_TIME_CFG_S：时区 4 + 时间 24 + DST 开关 4 + DST 配置 36 + 日期/时间格式 8 + 保留 212
    private const int TimeCfgSize = 288;
    private const int TimeCfgTimeOffset = 4;
    private const int TimeCfgEnableDstOffset = 28;
    private const int TimeCfgDstBeginOffset = 32;
    private const int TimeCfgDstEndOffset = 48;
    private const int TimeCfgDstBiasOffset = 64;
    private const int TimeReadBackToleranceSeconds = 5;
    // NETDEV_RECORD_PLAN_CFG_INFO_S（8984 字节）与录像计划命令。
    private const int GetRecordPlanInfo = 270;
    private const int SetRecordPlanInfo = 271;
    private const int RecordPlanInfoSize = 8984;
    private const int RecordPlanEnableOffset = 0;
    private const int WeekPlanEnableOffset = 48;
    private const int WeekPlanDayCountOffset = 52;
    private const int WeekPlanDaysOffset = 56;
    private const int WeekPlanMaxDays = 8;
    private const int DayPlanSize = 1064;
    private const int DayPlanIndexOffset = 0;
    private const int DayPlanSectionCountOffset = 4;
    private const int DayPlanSectionsOffset = 8;
    private const int DayPlanMaxSections = 8;
    private const int TimeSectionSize = 132;
    private const int TimeSectionBeginOffset = 0;
    private const int TimeSectionEndOffset = 64;
    private const int TimeSectionArmingTypeOffset = 128;
    private const int TimedArmingType = 0;           // NETDEV_ARMING_TYPE_TIMING
    private const int StreamIndexMain = 0;           // NETDEV_LIVE_STREAM_INDEX_MAIN
    private const int PictureFormatJpg = 1;          // NETDEV_PICTURE_JPG

    private readonly ConcurrentDictionary<string, UniviewSession> _sessions = new();
    private readonly ConcurrentDictionary<nint, UniviewSession> _sessionsByUserId = new();
    private readonly object _initializationLock = new();
    private readonly ILogger<UniviewNvrAdapter> _logger;
    private readonly UniviewNative.ExceptionCallback _exceptionCallback;
    private bool _initialized;
    private bool _disposed;

    public UniviewNvrAdapter(ILogger<UniviewNvrAdapter> logger)
    {
        _logger = logger;
        NativeSdkLibraryResolver.EnsureRegistered();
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
            var infoSize = Marshal.SizeOf<UniviewDeviceInfo>();
            var infoBuffer = Marshal.AllocHGlobal(infoSize);
            try
            {
                Marshal.Copy(new byte[infoSize], 0, infoBuffer, infoSize);
                // SDK 参数是 16 位端口；unchecked 保留 32768-65535 的原始二进制值。
                var port = unchecked((short)(ushort)request.Port);
                var userId = UniviewNative.NETDEV_Login(
                    request.Host,
                    port,
                    request.Username,
                    request.Password,
                    infoBuffer);

                if (userId == IntPtr.Zero)
                {
                    var error = UniviewNative.NETDEV_GetLastError();
                    return Task.FromResult(LoginFailed(error));
                }

                var deviceInfo = Marshal.PtrToStructure<UniviewDeviceInfo>(infoBuffer);
                var token = Guid.NewGuid().ToString("N");
                var session = new UniviewSession(
                    token,
                    userId,
                    Math.Max(0, deviceInfo.ChannelCount));
                _sessions[token] = session;
                _sessionsByUserId[userId] = session;
                return Task.FromResult(new AdapterLoginResult(true, false, token, null));
            }
            finally
            {
                Marshal.FreeHGlobal(infoBuffer);
            }
        }
        catch (Exception exception) when (IsSdkLoadException(exception))
        {
            _logger.LogError(exception, "Failed to load Uniview NetDEVSDK");
            return Task.FromResult(SdkUnavailable(exception));
        }
    }

    public Task LogoutAsync(string sessionToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_sessions.TryRemove(sessionToken, out var session))
        {
            _sessionsByUserId.TryRemove(session.UserId, out _);
            UniviewNative.NETDEV_Logout(session.UserId);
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
                    "The Uniview SDK session no longer exists.")));
        }

        if (!session.Connected)
        {
            return Task.FromResult(new AdapterProbeResult(
                false,
                new ConnectionError(
                    "VENDOR_CONNECTION_LOST",
                    "Uniview SDK reported that the device connection was lost.",
                    session.LastVendorCode)));
        }

        if (TryQueryChannels(session, out _, out var error))
        {
            return Task.FromResult(new AdapterProbeResult(true, null));
        }

        return Task.FromResult(new AdapterProbeResult(
            false,
            new ConnectionError(
                "VENDOR_OPERATION_FAILED",
                "Uniview health probe failed.",
                $"UNIVIEW_{error}")));
    }

    public Task<IReadOnlyList<NvrChannelStatus>> GetChannelsAsync(
        string sessionToken,
        string host,
        CancellationToken cancellationToken)
    {
        _ = host;
        cancellationToken.ThrowIfCancellationRequested();
        var session = GetSession(sessionToken);

        if (!TryQueryChannels(session, out var nativeChannels, out var error))
        {
            throw new GatewayException(
                502,
                "VENDOR_OPERATION_FAILED",
                "Uniview channel state query failed.",
                new { vendorCode = $"UNIVIEW_{error}" });
        }

        var observedAt = DateTimeOffset.UtcNow;
        IReadOnlyList<NvrChannelStatus> channels = nativeChannels
            .Select((channel, index) =>
            {
                var channelNo = channel.ChannelId > 0 ? channel.ChannelId : index + 1;
                var online = channel.Status == 1;
                return new NvrChannelStatus(
                    channelNo,
                    DecodeChannelName(channel.ChannelName),
                    online,
                    online ? SignalStatus.Normal : SignalStatus.Offline,
                    $"UNIVIEW_STATUS_{channel.Status}",
                    observedAt);
            })
            .OrderBy(channel => channel.ChannelNo)
            .ToArray();

        return Task.FromResult(channels);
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

        // NetDEVSDK 字符串统一为 UTF-8；NETDEV_CHN_INFO_S.szChnName 为 256 字节定长字段，
        // 但回读结构 szChnName[64] 仅 64 字节，按 63 字节上限校验避免回读截断。
        var nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length == 0 || nameBytes.Length > UniviewChannelNameMaxBytes)
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "INVALID_CHANNEL_NAME",
                $"宇视通道名称字节长度 {nameBytes.Length} 超出上限（最多 {UniviewChannelNameMaxBytes} 字节）。",
                "UNIVIEW_NAME_TOO_LONG"));
        }

        // 先读取当前通道列表，确认目标通道存在；通道不存在时不得写入。
        if (!TryQueryChannels(session, out var channels, out var error))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "读取宇视通道列表失败。",
                $"UNIVIEW_{error}"));
        }

        if (!ContainsChannel(channels, channelNo))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "CHANNEL_NOT_FOUND",
                $"通道不存在: {channelNo}",
                "UNIVIEW_CHANNEL_NOT_FOUND"));
        }

        // NETDEV_CHN_INFO_S { UINT32 udwChannelID; CHAR szChnName[256]; BYTE byRes[128]; }
        // 结构只承载通道号与名称，其余字段清零后交给 SDK。
        var infoSize = UniviewModifyChnInfoBufferSize;
        var buffer = Marshal.AllocHGlobal(infoSize);
        try
        {
            Marshal.Copy(new byte[infoSize], 0, buffer, infoSize);
            Marshal.WriteInt32(buffer, 0, channelNo);
            Marshal.Copy(nameBytes, 0, IntPtr.Add(buffer, UniviewModifyChnInfoNameOffset), nameBytes.Length);

            if (!UniviewNative.NETDEV_ModifyChnInfo(session.UserId, buffer))
            {
                var modifyError = UniviewNative.NETDEV_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"宇视通道名称写入失败（通道 {channelNo}）。",
                    $"UNIVIEW_{modifyError}"));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        if (!TryQueryChannels(session, out var readBackChannels, out var readBackError))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VERIFY_FAILED",
                "回读宇视通道名称失败。",
                $"UNIVIEW_{readBackError}"));
        }

        var readBack = FindChannelName(readBackChannels, channelNo);
        if (!string.Equals(readBack, name, StringComparison.Ordinal))
        {
            return Task.FromResult(AdapterOperationResult.Fail(
                "VERIFY_FAILED",
                $"回读宇视通道名称不一致：期望 \"{name}\"，实际 \"{readBack ?? string.Empty}\"。",
                "UNIVIEW_READBACK_MISMATCH"));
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

        // 读取完整时间配置：既能拿到设备当前本地时间，也用于稍后原样写回其他字段。
        var buffer = Marshal.AllocHGlobal(TimeCfgSize);
        try
        {
            ZeroMemory(buffer, TimeCfgSize);
            if (!UniviewNative.NETDEV_GetSystemTimeCfg(session.UserId, buffer))
            {
                var error = UniviewNative.NETDEV_GetLastError();
                return Task.FromResult(AdapterTimeAdjustResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"读取宇视设备时间配置失败（错误码 {error}）。",
                    $"UNIVIEW_{error}"));
            }

            if (!TryParseUniviewTime(buffer, out var deviceWall))
            {
                return Task.FromResult(AdapterTimeAdjustResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    "读取宇视设备时间失败：返回的时间字段无效。",
                    "UNIVIEW_TIME_INVALID"));
            }

            var zoneValue = Marshal.ReadInt32(buffer, 0);
            if (!TryMapUniviewZone(zoneValue, out var standardOffset))
            {
                return Task.FromResult(AdapterTimeAdjustResult.Fail(
                    "VENDOR_NOT_SUPPORTED",
                    $"不支持的宇视时区枚举值 {zoneValue}，无法换算设备本地时间。",
                    $"UNIVIEW_TIMEZONE_{zoneValue}"));
            }

            var effectiveOffset = standardOffset;
            if (Marshal.ReadInt32(buffer, TimeCfgEnableDstOffset) != 0)
            {
                var beginMonth = Marshal.ReadInt32(buffer, TimeCfgDstBeginOffset);
                var beginWeek = Marshal.ReadInt32(buffer, TimeCfgDstBeginOffset + 4);
                var beginDay = Marshal.ReadInt32(buffer, TimeCfgDstBeginOffset + 8);
                var beginHour = Marshal.ReadInt32(buffer, TimeCfgDstBeginOffset + 12);
                var endMonth = Marshal.ReadInt32(buffer, TimeCfgDstEndOffset);
                var endWeek = Marshal.ReadInt32(buffer, TimeCfgDstEndOffset + 4);
                var endDay = Marshal.ReadInt32(buffer, TimeCfgDstEndOffset + 8);
                var endHour = Marshal.ReadInt32(buffer, TimeCfgDstEndOffset + 12);
                var offsetMinutes = Marshal.ReadInt32(buffer, TimeCfgDstBiasOffset);
                var validRule =
                    beginMonth is >= 1 and <= 12 &&
                    endMonth is >= 1 and <= 12 &&
                    beginWeek is >= 1 and <= 5 &&
                    endWeek is >= 1 and <= 5 &&
                    beginDay is >= 0 and <= 6 &&
                    endDay is >= 0 and <= 6 &&
                    beginHour is >= 0 and <= 23 &&
                    endHour is >= 0 and <= 23 &&
                    offsetMinutes is 30 or 60 or 90 or 120;
                if (!validRule)
                {
                    return Task.FromResult(AdapterTimeAdjustResult.Fail(
                        "VENDOR_NOT_SUPPORTED",
                        "宇视设备夏令时配置无效，无法在不修改夏令时配置的前提下校时。",
                        "UNIVIEW_DST_INVALID"));
                }

                var standardLocalNow = utcWall + standardOffset;
                var begin = DeviceTimeMath.ResolveMonthlyPoint(
                    standardLocalNow.Year, beginMonth, beginWeek - 1, beginDay, beginHour, 0);
                var end = DeviceTimeMath.ResolveMonthlyPoint(
                    standardLocalNow.Year, endMonth, endWeek - 1, endDay, endHour, 0);
                if (DeviceTimeMath.IsWithinWindow(standardLocalNow, begin, end))
                {
                    effectiveOffset = standardOffset + TimeSpan.FromMinutes(offsetMinutes);
                }
            }

            if (effectiveOffset > TimeSpan.FromHours(14) || effectiveOffset < TimeSpan.FromHours(-14))
            {
                return Task.FromResult(AdapterTimeAdjustResult.Fail(
                    "VENDOR_NOT_SUPPORTED",
                    $"宇视设备时区偏移 {effectiveOffset} 超出支持范围。",
                    "UNIVIEW_TIMEZONE_OUT_OF_RANGE"));
            }

            var deviceBefore = DeviceTimeMath.AtOffset(deviceWall, effectiveOffset);
            var skew = deviceBefore - gatewayUtc;
            var targetWall = utcWall + effectiveOffset;
            var target = DeviceTimeMath.AtOffset(targetWall, effectiveOffset);

            // 只覆盖 stTime 六个字段，时区、夏令时、日期/时间格式及保留字段原样写回。
            WriteUniviewTime(buffer, targetWall);
            if (!UniviewNative.NETDEV_SetSystemTimeCfg(session.UserId, buffer))
            {
                var error = UniviewNative.NETDEV_GetLastError();
                return Task.FromResult(AdapterTimeAdjustResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"写入宇视设备时间失败（错误码 {error}）。",
                    $"UNIVIEW_{error}",
                    deviceBefore,
                    target,
                    null,
                    skew));
            }

            ZeroMemory(buffer, TimeCfgSize);
            if (!UniviewNative.NETDEV_GetSystemTimeCfg(session.UserId, buffer))
            {
                var error = UniviewNative.NETDEV_GetLastError();
                return Task.FromResult(AdapterTimeAdjustResult.Fail(
                    "VERIFY_FAILED",
                    "回读宇视设备时间失败。",
                    $"UNIVIEW_{error}",
                    deviceBefore,
                    target,
                    null,
                    skew));
            }

            if (!TryParseUniviewTime(buffer, out var afterWall))
            {
                return Task.FromResult(AdapterTimeAdjustResult.Fail(
                    "VERIFY_FAILED",
                    "回读宇视设备时间失败：返回的时间字段无效。",
                    "UNIVIEW_TIME_INVALID",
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
                    $"回读宇视设备时间与写入目标偏差 {Math.Round(deviation.TotalSeconds)} 秒，超过 {TimeReadBackToleranceSeconds} 秒。",
                    "UNIVIEW_READBACK_MISMATCH",
                    deviceBefore,
                    target,
                    deviceAfter,
                    skew));
            }

            return Task.FromResult(AdapterTimeAdjustResult.Ok(deviceBefore, target, deviceAfter, skew));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// 配置通道录像计划：读取 NETDEV_RECORD_PLAN_CFG_INFO_S，整周替换录像计划使能与每日时间段，
    /// 保留冗余存储、预录/延时、模板等字段；写入后回读解析并按语义比较。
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
        var planDays = RecordScheduleRules.GetEffectiveDays(plan);

        for (var day = 0; day < RecordScheduleRules.DaysPerWeek; day++)
        {
            var sectionCount = planDays[day].AllDay ? 1 : planDays[day].Segments.Count;
            if (sectionCount > DayPlanMaxSections)
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_NOT_SUPPORTED",
                    $"宇视设备每天最多支持 {DayPlanMaxSections} 个录像时间段（dayOfWeek={day} 提交 {sectionCount} 段）。",
                    "UNIVIEW_SEGMENT_LIMIT"));
            }
        }

        var buffer = Marshal.AllocHGlobal(RecordPlanInfoSize);
        try
        {
            ZeroMemory(buffer, RecordPlanInfoSize);
            var bytesReturned = 0;
            if (!UniviewNative.NETDEV_GetDevConfig(
                    session.UserId,
                    channelNo,
                    GetRecordPlanInfo,
                    buffer,
                    RecordPlanInfoSize,
                    ref bytesReturned))
            {
                var error = UniviewNative.NETDEV_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"读取宇视录像计划失败（通道 {channelNo}，错误码 {error}）。",
                    $"UNIVIEW_{error}"));
            }

            // 只覆盖录像计划使能、周计划使能与每日时间段字段，保留其它字段。
            Marshal.WriteInt32(buffer, RecordPlanEnableOffset, plan.RecordEnabled ? 1 : 0);
            Marshal.WriteInt32(buffer, WeekPlanEnableOffset, plan.RecordEnabled ? 1 : 0);
            ZeroMemory(
                IntPtr.Add(buffer, WeekPlanDayCountOffset),
                4 + WeekPlanMaxDays * DayPlanSize);

            if (plan.RecordEnabled)
            {
                for (var day = 0; day < RecordScheduleRules.DaysPerWeek; day++)
                {
                    var dayOffset = WeekPlanDaysOffset + day * DayPlanSize;
                    Marshal.WriteInt32(buffer, dayOffset + DayPlanIndexOffset, MapToUniviewWeekDay(day));
                    var dayPlan = planDays[day];
                    if (dayPlan.AllDay)
                    {
                        Marshal.WriteInt32(buffer, dayOffset + DayPlanSectionCountOffset, 1);
                        WriteUniviewTimeSection(
                            buffer,
                            dayOffset + DayPlanSectionsOffset,
                            0,
                            RecordScheduleRules.MinutesPerDay);
                        continue;
                    }

                    Marshal.WriteInt32(
                        buffer,
                        dayOffset + DayPlanSectionCountOffset,
                        dayPlan.Segments.Count);
                    for (var slot = 0; slot < dayPlan.Segments.Count; slot++)
                    {
                        var segment = dayPlan.Segments[slot];
                        WriteUniviewTimeSection(
                            buffer,
                            dayOffset + DayPlanSectionsOffset + slot * TimeSectionSize,
                            segment.StartMinute,
                            segment.EndMinute);
                    }
                }

                Marshal.WriteInt32(buffer, WeekPlanDayCountOffset, RecordScheduleRules.DaysPerWeek);
            }

            if (!UniviewNative.NETDEV_SetDevConfig(
                    session.UserId,
                    channelNo,
                    SetRecordPlanInfo,
                    buffer,
                    RecordPlanInfoSize))
            {
                var error = UniviewNative.NETDEV_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"写入宇视录像计划失败（通道 {channelNo}，错误码 {error}）。",
                    $"UNIVIEW_{error}"));
            }

            ZeroMemory(buffer, RecordPlanInfoSize);
            bytesReturned = 0;
            if (!UniviewNative.NETDEV_GetDevConfig(
                    session.UserId,
                    channelNo,
                    GetRecordPlanInfo,
                    buffer,
                    RecordPlanInfoSize,
                    ref bytesReturned))
            {
                var error = UniviewNative.NETDEV_GetLastError();
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读宇视录像计划失败（错误码 {error}）。",
                    $"UNIVIEW_{error}"));
            }

            if (!TryParseUniviewRecordPlan(buffer, out var readBack, out var invalidReason))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读宇视录像计划数据无效：{invalidReason}。",
                    "UNIVIEW_RECORDSCHED_INVALID"));
            }

            if (!RecordScheduleRules.AreEquivalent(plan, readBack))
            {
                return Task.FromResult(AdapterOperationResult.Fail(
                    "VERIFY_FAILED",
                    $"回读宇视录像计划与请求不一致：期望 {RecordScheduleRules.Describe(plan)}，实际 {RecordScheduleRules.Describe(readBack)}。",
                    "UNIVIEW_RECORDSCHED_MISMATCH"));
            }

            return Task.FromResult(AdapterOperationResult.Ok());
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// 使用 NETDEV_CaptureNoPreviewV2 抓取主码流 JPEG 到内存；失败时回退到临时文件接口并立即删除文件。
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
                "The Uniview SDK session no longer exists."));
        }

        var memoryResult = TryCaptureNoPreviewV2(session.UserId, channelNo);
        if (memoryResult.Success)
        {
            return Task.FromResult(memoryResult);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var fileResult = TryCaptureNoPreviewToTempFile(session.UserId, channelNo);
        if (fileResult.Success)
        {
            return Task.FromResult(fileResult);
        }

        return Task.FromResult(memoryResult.Error is not null ? memoryResult : fileResult);
    }

    private static AdapterSnapshotResult TryCaptureNoPreviewV2(IntPtr userId, int channelNo)
    {
        var bufferSize = JpegImage.InitialBufferBytes;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                var realSize = 0;
                if (UniviewNative.NETDEV_CaptureNoPreviewV2(
                        userId,
                        channelNo,
                        StreamIndexMain,
                        PictureFormatJpg,
                        bufferSize,
                        buffer,
                        ref realSize))
                {
                    if (realSize <= 0 || realSize > bufferSize)
                    {
                        return AdapterSnapshotResult.Fail(
                            "VENDOR_OPERATION_FAILED",
                            $"宇视抓图返回长度无效（通道 {channelNo}）。",
                            "UNIVIEW_SNAP_INVALID_SIZE");
                    }

                    var jpeg = new byte[realSize];
                    Marshal.Copy(buffer, jpeg, 0, realSize);
                    return JpegImage.FromBytes(jpeg, "UNIVIEW");
                }

                var error = UniviewNative.NETDEV_GetLastError();
                if (bufferSize < JpegImage.MaxBufferBytes)
                {
                    bufferSize = JpegImage.MaxBufferBytes;
                    continue;
                }

                return AdapterSnapshotResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"宇视通道抓图失败（通道 {channelNo}，错误码 {error}）。",
                    $"UNIVIEW_{error}");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static AdapterSnapshotResult TryCaptureNoPreviewToTempFile(IntPtr userId, int channelNo)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nvrgw-snap-{Guid.NewGuid():N}.jpg");
        try
        {
            if (!UniviewNative.NETDEV_CaptureNoPreview(
                    userId,
                    channelNo,
                    StreamIndexMain,
                    path,
                    PictureFormatJpg))
            {
                var error = UniviewNative.NETDEV_GetLastError();
                return AdapterSnapshotResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"宇视通道抓图失败（通道 {channelNo}，错误码 {error}）。",
                    $"UNIVIEW_{error}");
            }

            if (!File.Exists(path))
            {
                return AdapterSnapshotResult.Fail(
                    "VENDOR_OPERATION_FAILED",
                    $"宇视抓图未生成图片文件（通道 {channelNo}）。",
                    "UNIVIEW_SNAP_FILE_MISSING");
            }

            var jpeg = File.ReadAllBytes(path);
            return JpegImage.FromBytes(jpeg, "UNIVIEW");
        }
        finally
        {
            TryDeleteTempFile(path);
        }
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

    private static void WriteUniviewTimeSection(
        IntPtr buffer,
        int offset,
        int startMinute,
        int endMinute)
    {
        WriteFixedAscii(buffer, offset + TimeSectionBeginOffset, FormatUniviewScheduleTime(startMinute));
        WriteFixedAscii(buffer, offset + TimeSectionEndOffset, FormatUniviewScheduleTime(endMinute));
        Marshal.WriteInt32(buffer, offset + TimeSectionArmingTypeOffset, TimedArmingType);
    }

    private static string FormatUniviewScheduleTime(int minute)
    {
        if (minute == RecordScheduleRules.MinutesPerDay)
        {
            return "24:00:00";
        }

        var hour = minute / 60;
        var minuteOfHour = minute % 60;
        return $"{hour:00}:{minuteOfHour:00}:00";
    }

    private static void WriteFixedAscii(IntPtr buffer, int offset, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        Marshal.Copy(bytes, 0, IntPtr.Add(buffer, offset), bytes.Length);
    }

    private static string ReadFixedAscii(IntPtr buffer, int offset, int maxLength)
    {
        var bytes = new byte[maxLength];
        Marshal.Copy(IntPtr.Add(buffer, offset), bytes, 0, maxLength);
        var terminator = Array.IndexOf(bytes, (byte)0);
        var length = terminator < 0 ? bytes.Length : terminator;
        return Encoding.ASCII.GetString(bytes, 0, length).Trim();
    }

    private static bool TryParseUniviewScheduleTime(string? text, bool allowEndOfDay, out int minute)
    {
        minute = 0;
        if (string.IsNullOrEmpty(text) || (text.Length != 5 && text.Length != 8))
        {
            return false;
        }

        if (text[2] != ':' || (text.Length == 8 && text[5] != ':'))
        {
            return false;
        }

        for (var index = 0; index < text.Length; index++)
        {
            if (index == 2 || index == 5)
            {
                continue;
            }

            if (text[index] is < '0' or > '9')
            {
                return false;
            }
        }

        var hour = (text[0] - '0') * 10 + (text[1] - '0');
        var minuteOfHour = (text[3] - '0') * 10 + (text[4] - '0');
        var second = text.Length == 8 ? (text[6] - '0') * 10 + (text[7] - '0') : 0;
        if (minuteOfHour > 59 || second > 59)
        {
            return false;
        }

        if (hour == 24)
        {
            if (!allowEndOfDay || minuteOfHour != 0 || second != 0)
            {
                return false;
            }

            minute = RecordScheduleRules.MinutesPerDay;
            return true;
        }

        if (hour > 23)
        {
            return false;
        }

        minute = hour * 60 + minuteOfHour;
        return true;
    }

    private static bool TryParseUniviewRecordPlan(
        IntPtr buffer,
        out RecordSchedulePlan plan,
        out string? invalidReason)
    {
        plan = RecordScheduleRules.CreateEmpty();
        invalidReason = null;
        var planEnabled = Marshal.ReadInt32(buffer, RecordPlanEnableOffset) != 0;
        var weekEnabled = Marshal.ReadInt32(buffer, WeekPlanEnableOffset) != 0;
        var dayCount = Marshal.ReadInt32(buffer, WeekPlanDayCountOffset);
        if (dayCount < 0 || dayCount > WeekPlanMaxDays)
        {
            invalidReason = $"周计划天数无效: {dayCount}";
            return false;
        }

        if (!planEnabled || !weekEnabled)
        {
            return true;
        }

        var days = new RecordScheduleDay[RecordScheduleRules.DaysPerWeek];
        for (var day = 0; day < RecordScheduleRules.DaysPerWeek; day++)
        {
            days[day] = new RecordScheduleDay(false, Array.Empty<RecordScheduleSegment>());
        }

        var seenDays = new bool[RecordScheduleRules.DaysPerWeek];
        for (var index = 0; index < dayCount; index++)
        {
            var dayOffset = WeekPlanDaysOffset + index * DayPlanSize;
            var weekIndex = Marshal.ReadInt32(buffer, dayOffset + DayPlanIndexOffset);
            if (weekIndex == 8)
            {
                // 节假日计划项不参与周计划语义比较。
                continue;
            }

            if (!TryMapFromUniviewWeekDay(weekIndex, out var compatDay))
            {
                invalidReason = $"无效的星期索引: {weekIndex}";
                return false;
            }

            if (seenDays[compatDay])
            {
                invalidReason = $"重复的星期索引: {weekIndex}";
                return false;
            }

            seenDays[compatDay] = true;
            var sectionCount = Marshal.ReadInt32(buffer, dayOffset + DayPlanSectionCountOffset);
            if (sectionCount < 0 || sectionCount > DayPlanMaxSections)
            {
                invalidReason = $"dayOfWeek={compatDay} 的时间段数量无效: {sectionCount}";
                return false;
            }

            var segments = new List<RecordScheduleSegment>();
            for (var slot = 0; slot < sectionCount; slot++)
            {
                var sectionOffset = dayOffset + DayPlanSectionsOffset + slot * TimeSectionSize;
                var armingType = Marshal.ReadInt32(buffer, sectionOffset + TimeSectionArmingTypeOffset);
                if (armingType != TimedArmingType)
                {
                    continue;
                }

                var beginText = ReadFixedAscii(buffer, sectionOffset + TimeSectionBeginOffset, 64);
                var endText = ReadFixedAscii(buffer, sectionOffset + TimeSectionEndOffset, 64);
                if (!TryParseUniviewScheduleTime(beginText, false, out var begin) ||
                    !TryParseUniviewScheduleTime(endText, true, out var end) ||
                    end <= begin)
                {
                    invalidReason =
                        $"dayOfWeek={compatDay} 的第 {slot + 1} 个时间段无效（{beginText}-{endText}）";
                    return false;
                }

                segments.Add(new RecordScheduleSegment(begin, end));
            }

            days[compatDay] = new RecordScheduleDay(false, segments.ToArray());
        }

        plan = new RecordSchedulePlan(true, days);
        return true;
    }

    // 兼容接口 dayOfWeek：0=周日、1=周一、…、6=周六；宇视：1=周一、…、7=周日。
    private static int MapToUniviewWeekDay(int compatDay)
        => compatDay == 0 ? 7 : compatDay;

    private static bool TryMapFromUniviewWeekDay(int weekDay, out int compatDay)
    {
        if (weekDay is >= 1 and <= 6)
        {
            compatDay = weekDay;
            return true;
        }

        if (weekDay == 7)
        {
            compatDay = 0;
            return true;
        }

        compatDay = -1;
        return false;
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
                UniviewNative.NETDEV_Logout(session.UserId);
            }

            _sessions.Clear();
            _sessionsByUserId.Clear();
            if (_initialized)
            {
                UniviewNative.NETDEV_Cleanup();
            }
        }
    }

    private void EnsureInitialized()
    {
        lock (_initializationLock)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(UniviewNvrAdapter));
            }

            if (_initialized)
            {
                return;
            }

            if (UniviewNative.NETDEV_Init() <= 0)
            {
                throw new InvalidOperationException(
                    $"NETDEV_Init failed with error {UniviewNative.NETDEV_GetLastError()}.");
            }

            UniviewNative.NETDEV_SetExceptionCallBack(_exceptionCallback, IntPtr.Zero);
            _initialized = true;
        }
    }

    private static void ZeroMemory(IntPtr buffer, int size)
        => Marshal.Copy(new byte[size], 0, buffer, size);

    private static bool TryParseUniviewTime(IntPtr buffer, out DateTime value)
    {
        value = default;
        var year = Marshal.ReadInt32(buffer, TimeCfgTimeOffset);
        var month = Marshal.ReadInt32(buffer, TimeCfgTimeOffset + 4);
        var day = Marshal.ReadInt32(buffer, TimeCfgTimeOffset + 8);
        var hour = Marshal.ReadInt32(buffer, TimeCfgTimeOffset + 12);
        var minute = Marshal.ReadInt32(buffer, TimeCfgTimeOffset + 16);
        var second = Marshal.ReadInt32(buffer, TimeCfgTimeOffset + 20);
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

    private static void WriteUniviewTime(IntPtr buffer, DateTime value)
    {
        Marshal.WriteInt32(buffer, TimeCfgTimeOffset, value.Year);
        Marshal.WriteInt32(buffer, TimeCfgTimeOffset + 4, value.Month);
        Marshal.WriteInt32(buffer, TimeCfgTimeOffset + 8, value.Day);
        Marshal.WriteInt32(buffer, TimeCfgTimeOffset + 12, value.Hour);
        Marshal.WriteInt32(buffer, TimeCfgTimeOffset + 16, value.Minute);
        Marshal.WriteInt32(buffer, TimeCfgTimeOffset + 20, value.Second);
    }

    /// <summary>NETDEV_TIME_ZONE_E 枚举值到 UTC 偏移的映射。</summary>
    private static bool TryMapUniviewZone(int zone, out TimeSpan offset)
    {
        var minutes = zone switch
        {
            0 => -12 * 60,
            1 => -11 * 60,
            2 => -10 * 60,
            3 => -9 * 60,
            4 => -8 * 60,
            5 => -7 * 60,
            6 => -6 * 60,
            7 => -5 * 60,
            8 => -270,  // W4:30
            9 => -4 * 60,
            10 => -210, // W3:30
            11 => -3 * 60,
            12 => -2 * 60,
            13 => -60,
            14 => 0,
            15 => 60,
            16 => 2 * 60,
            17 => 3 * 60,
            18 => 210,  // E3:30
            19 => 4 * 60,
            20 => 270,  // E4:30
            21 => 5 * 60,
            22 => 330,  // E5:30
            23 => 345,  // E5:45
            24 => 6 * 60,
            25 => 390,  // E6:30
            26 => 7 * 60,
            27 => 8 * 60,
            28 => 9 * 60,
            29 => 570,  // E9:30
            30 => 10 * 60,
            31 => 11 * 60,
            32 => 12 * 60,
            33 => 13 * 60,
            34 => -570, // W9:30
            35 => 510,  // E8:30
            36 => 525,  // E8:45
            37 => 630,  // E10:30
            38 => 765,  // E12:45
            39 => 14 * 60,
            _ => int.MinValue
        };

        if (minutes == int.MinValue)
        {
            offset = TimeSpan.Zero;
            return false;
        }

        offset = TimeSpan.FromMinutes(minutes);
        return true;
    }

    private bool TryQueryChannels(
        UniviewSession session,
        out IReadOnlyList<UniviewChannelDetail> channels,
        out int error)
    {
        // 设备返回值偶尔为 0，预留 256 个位置；正常情况按登录结果中的通道数分配。
        var capacity = Math.Clamp(session.ChannelCount > 0 ? session.ChannelCount : 256, 1, 2_048);
        var itemSize = Marshal.SizeOf<UniviewChannelDetail>();
        var buffer = Marshal.AllocHGlobal(checked(itemSize * capacity));
        try
        {
            var count = capacity;
            if (UniviewNative.NETDEV_QueryVideoChlDetailList(session.UserId, ref count, buffer) <= 0)
            {
                error = UniviewNative.NETDEV_GetLastError();
                channels = Array.Empty<UniviewChannelDetail>();
                return false;
            }

            var actualCount = Math.Clamp(count, 0, capacity);
            var result = new UniviewChannelDetail[actualCount];
            for (var index = 0; index < actualCount; index++)
            {
                result[index] = Marshal.PtrToStructure<UniviewChannelDetail>(
                    IntPtr.Add(buffer, index * itemSize));
            }

            error = 0;
            channels = result;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool ContainsChannel(IReadOnlyList<UniviewChannelDetail> channels, int channelNo)
    {
        for (var index = 0; index < channels.Count; index++)
        {
            var id = channels[index].ChannelId > 0 ? channels[index].ChannelId : index + 1;
            if (id == channelNo)
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindChannelName(IReadOnlyList<UniviewChannelDetail> channels, int channelNo)
    {
        for (var index = 0; index < channels.Count; index++)
        {
            var id = channels[index].ChannelId > 0 ? channels[index].ChannelId : index + 1;
            if (id == channelNo)
            {
                return DecodeChannelName(channels[index].ChannelName);
            }
        }

        return null;
    }

    private static string? DecodeChannelName(byte[]? block)
    {
        if (block is null || block.Length == 0)
        {
            return null;
        }

        var length = Array.IndexOf(block, (byte)0);
        if (length < 0)
        {
            length = block.Length;
        }

        if (length == 0)
        {
            return null;
        }

        var name = Encoding.UTF8.GetString(block, 0, length).Trim();
        return name.Length == 0 ? null : name;
    }

    private UniviewSession GetSession(string sessionToken)
    {
        if (_sessions.TryGetValue(sessionToken, out var session))
        {
            return session;
        }

        throw new GatewayException(
            409,
            "VENDOR_SESSION_NOT_FOUND",
            "The Uniview SDK session no longer exists.");
    }

    private void OnSdkException(
        IntPtr userId,
        int exceptionType,
        IntPtr alarmInfo,
        IntPtr exceptionHandle,
        IntPtr userData)
    {
        _ = alarmInfo;
        _ = exceptionHandle;
        _ = userData;

        if (!_sessionsByUserId.TryGetValue(userId, out var session))
        {
            return;
        }

        session.Connected = false;
        session.LastVendorCode = $"UNIVIEW_EXCEPTION_{exceptionType}";
        ConnectionStateChanged?.Invoke(new AdapterConnectionNotification(
            session.Token,
            false,
            session.LastVendorCode));
    }

    private static AdapterLoginResult LoginFailed(int error)
    {
        var authenticationFailed = error is 34 or 101 or 104 or 105 or 109;
        return new AdapterLoginResult(
            false,
            authenticationFailed,
            null,
            new ConnectionError(
                authenticationFailed
                    ? "CONNECTION_AUTHENTICATION_FAILED"
                    : "VENDOR_OPERATION_FAILED",
                authenticationFailed
                    ? "Uniview rejected the supplied credentials."
                    : "Uniview login failed.",
                $"UNIVIEW_{error}"));
    }

    private static AdapterLoginResult SdkUnavailable(Exception exception)
        => new(
            false,
            false,
            null,
            new ConnectionError(
                "VENDOR_SDK_UNAVAILABLE",
                $"Uniview SDK could not be loaded: {exception.GetType().Name}."));

    private static bool IsSdkLoadException(Exception exception)
        => exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or PlatformNotSupportedException;

    private sealed class UniviewSession
    {
        public UniviewSession(string token, IntPtr userId, int channelCount)
        {
            Token = token;
            UserId = userId;
            ChannelCount = channelCount;
        }

        public string Token { get; }
        public IntPtr UserId { get; }
        public int ChannelCount { get; }
        public volatile bool Connected = true;
        public string? LastVendorCode;
    }
}

internal static class UniviewNative
{
    // 使用逻辑名称，由 NativeSdkLibraryResolver 按当前操作系统选择 DLL 或 SO。
    private const string Library = NativeSdkLibraryResolver.Uniview;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void ExceptionCallback(
        IntPtr userId,
        int exceptionType,
        IntPtr alarmInfo,
        IntPtr exceptionHandle,
        IntPtr userData);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern int NETDEV_Init();

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern int NETDEV_Cleanup();

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern int NETDEV_SetExceptionCallBack(ExceptionCallback callback, IntPtr userData);

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    internal static extern IntPtr NETDEV_Login(
        string host,
        short port,
        string username,
        string password,
        IntPtr deviceInfo);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern int NETDEV_Logout(IntPtr userId);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern int NETDEV_QueryVideoChlDetailList(
        IntPtr userId,
        ref int channelCount,
        IntPtr channelList);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NETDEV_ModifyChnInfo(
        IntPtr userId,
        IntPtr channelInfo);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NETDEV_GetSystemTimeCfg(
        IntPtr userId,
        IntPtr timeCfg);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NETDEV_SetSystemTimeCfg(
        IntPtr userId,
        IntPtr timeCfg);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NETDEV_GetDevConfig(
        IntPtr userId,
        int channelId,
        int command,
        IntPtr outBuffer,
        int outBufferSize,
        ref int bytesReturned);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NETDEV_SetDevConfig(
        IntPtr userId,
        int channelId,
        int command,
        IntPtr inBuffer,
        int inBufferSize);

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    internal static extern int NETDEV_GetLastError();

    [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NETDEV_CaptureNoPreviewV2(
        IntPtr userId,
        int channelId,
        int streamType,
        int captureMode,
        int picBufferSize,
        IntPtr picBuffer,
        ref int picRealSize);

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool NETDEV_CaptureNoPreview(
        IntPtr userId,
        int channelId,
        int streamType,
        string fileName,
        int captureMode);
}

[StructLayout(LayoutKind.Sequential)]
internal struct UniviewDeviceInfo
{
    public int DeviceType;
    public short AlarmInputCount;
    public short AlarmOutputCount;
    public int ChannelCount;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
    public byte[] Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct UniviewChannelDetail
{
    public int ChannelId;
    public int PtzSupported;
    public int Status;
    public int StreamCount;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
    public byte[] ChannelName;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
    public byte[] Reserved;
}
