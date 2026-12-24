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
    private const int CameraStateQueryType = 0x0E;   // NET_QUERY_GET_CAMERA_STATE
    private const int CameraStateMaxChannels = 1024; // NET_MAX_CAMERA_CHANNEL_NUM
    private const int CameraStateInputSize = 12 + 4 * CameraStateMaxChannels;
    private const int CameraStateSize = 1032;        // NET_CAMERA_STATE_INFO: nChannel + emConnectionState + szReserved[1024]
    private const int DeviceOnlineState = 0x0035;    // NET_DEVSTATE_ONLINE：返回 DWORD，1 在线 / 0 断线

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly ConcurrentDictionary<string, DahuaSession> _sessions = new();
    private readonly ConcurrentDictionary<long, DahuaSession> _sessionsByLoginId = new();
    private readonly object _initializationLock = new();
    private readonly ILogger<DahuaNvrAdapter> _logger;
    private readonly DahuaNative.DisconnectCallback _disconnectCallback;
    private readonly DahuaNative.ReconnectCallback _reconnectCallback;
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
            _initialized = true;
        }
    }

    private (string?[] Names, int Count) ReadChannelNames(long loginId)
    {
        var names = new string?[MaxChannelNameCount];
        var buffer = new byte[MaxChannelNameCount * ChannelNameLength];
        var count = 0;

        if (!DahuaNative.CLIENT_QueryChannelName(loginId, buffer, buffer.Length, ref count, 3_000))
        {
            _logger.LogDebug(
                "Dahua channel name query failed with 0x{Error:X8}",
                DahuaNative.CLIENT_GetLastError());
            return (names, 0);
        }

        count = Math.Clamp(count, 0, MaxChannelNameCount);
        for (var index = 0; index < count; index++)
        {
            names[index] = DecodeChannelName(buffer.AsSpan(index * ChannelNameLength, ChannelNameLength));
        }

        return (names, count);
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
