using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 大华 NetSDK 接入层。登录句柄按原生 LLONG 使用 64 位整数，避免 x64 进程中句柄截断。
/// </summary>
public sealed class DahuaNvrAdapter : INvrAdapter, IDisposable
{
    private const int VirtualCameraState = 0x003A;

    private readonly ConcurrentDictionary<string, DahuaSession> _sessions = new();
    private readonly ConcurrentDictionary<long, DahuaSession> _sessionsByLoginId = new();
    private readonly object _initializationLock = new();
    private readonly ILogger<DahuaNvrAdapter> _logger;
    private readonly DahuaNative.DisconnectCallback _disconnectCallback;
    private readonly DahuaNative.ReconnectCallback _reconnectCallback;
    private bool _initialized;
    private bool _disposed;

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
        var channels = new List<NvrChannelStatus>(session.ChannelCount);

        for (var index = 0; index < session.ChannelCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = DahuaVirtualCameraState.Create(index + 1);
            var returnedLength = 0;
            var size = Marshal.SizeOf<DahuaVirtualCameraState>();

            if (!DahuaNative.CLIENT_QueryDevState(
                    session.LoginId,
                    VirtualCameraState,
                    ref state,
                    size,
                    ref returnedLength,
                    3_000))
            {
                var error = DahuaNative.CLIENT_GetLastError();
                throw new GatewayException(
                    502,
                    "VENDOR_OPERATION_FAILED",
                    "Dahua channel state query failed.",
                    new { vendorCode = $"DAHUA_0x{error:X8}", channel = index + 1 });
            }

            var online = state.ConnectionState == DahuaConnectState.Connected;
            var signal = state.ConnectionState switch
            {
                DahuaConnectState.Connected => SignalStatus.Normal,
                DahuaConnectState.Connecting => SignalStatus.Unknown,
                _ => SignalStatus.Offline
            };

            channels.Add(new NvrChannelStatus(
                state.ChannelId,
                null,
                online,
                signal,
                $"DAHUA_{state.ConnectionState.ToString().ToUpperInvariant()}",
                DateTimeOffset.UtcNow));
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

internal enum DahuaConnectState
{
    Unconnected = 0,
    Connecting = 1,
    Connected = 2,
    Error = 255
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
    internal static extern bool CLIENT_QueryDevState(
        long loginId,
        int stateType,
        ref DahuaVirtualCameraState state,
        int stateSize,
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

[StructLayout(LayoutKind.Sequential)]
internal struct DahuaVirtualCameraState
{
    public uint Size;
    public int ChannelId;
    public DahuaConnectState ConnectionState;
    public uint PoePort;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
    public byte[] DeviceName;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
    public byte[] DeviceType;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
    public byte[] SystemType;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
    public byte[] SerialNumber;
    public int VideoInputCount;
    public int AudioInputCount;
    public int AlarmOutputCount;

    public static DahuaVirtualCameraState Create(int channelId)
    {
        var value = new DahuaVirtualCameraState
        {
            ChannelId = channelId,
            DeviceName = new byte[64],
            DeviceType = new byte[128],
            SystemType = new byte[128],
            SerialNumber = new byte[48]
        };
        value.Size = (uint)Marshal.SizeOf<DahuaVirtualCameraState>();
        return value;
    }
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
