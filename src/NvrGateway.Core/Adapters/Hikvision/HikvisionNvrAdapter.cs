using System.Collections.Concurrent;
using System.Runtime.InteropServices;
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
    private const int MaxChannelsPerGroup = 64;

    private readonly ConcurrentDictionary<string, HikSession> _sessions = new();
    private readonly ConcurrentDictionary<int, HikSession> _sessionsByUserId = new();
    private readonly object _initializationLock = new();
    private readonly ILogger<HikvisionNvrAdapter> _logger;
    private readonly HikNative.ExceptionCallback _exceptionCallback;
    private bool _initialized;
    private bool _disposed;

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

            var deviceInfo = HikDeviceInfoV30.Create();
            var userId = HikNative.NET_DVR_Login_V30(
                request.Host,
                request.Port,
                request.Username,
                request.Password,
                ref deviceInfo);

            if (userId < 0)
            {
                var error = HikNative.NET_DVR_GetLastError();
                return Task.FromResult(LoginFailed(error));
            }

            var token = Guid.NewGuid().ToString("N");
            var session = new HikSession(token, userId, deviceInfo);
            _sessions[token] = session;
            _sessionsByUserId[userId] = session;

            return Task.FromResult(new AdapterLoginResult(true, false, token, null));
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
                null,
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
                        null,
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
        return new AdapterLoginResult(
            false,
            authenticationFailed,
            null,
            new ConnectionError(
                authenticationFailed
                    ? "CONNECTION_AUTHENTICATION_FAILED"
                    : "VENDOR_OPERATION_FAILED",
                authenticationFailed
                    ? "Hikvision rejected the supplied credentials."
                    : "Hikvision login failed.",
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
        public HikSession(string token, int userId, HikDeviceInfoV30 deviceInfo)
        {
            Token = token;
            UserId = userId;
            DeviceInfo = deviceInfo;
        }

        public string Token { get; }
        public int UserId { get; }
        public HikDeviceInfoV30 DeviceInfo { get; }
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

    [DllImport(Library, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    internal static extern int NET_DVR_Login_V30(
        string host,
        int port,
        string username,
        string password,
        ref HikDeviceInfoV30 deviceInfo);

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
    internal static extern bool NET_DVR_GetDVRWorkState(
        int userId,
        ref HikWorkState workState);
}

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
