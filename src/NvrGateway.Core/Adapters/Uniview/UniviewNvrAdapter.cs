using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 宇视 NetDEVSDK 接入层，仅调用设备登录和视频通道详情接口，不启动实况预览。
/// </summary>
public sealed class UniviewNvrAdapter : INvrAdapter, IDisposable
{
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
                    null,
                    online,
                    online ? SignalStatus.Normal : SignalStatus.Offline,
                    $"UNIVIEW_STATUS_{channel.Status}",
                    observedAt);
            })
            .OrderBy(channel => channel.ChannelNo)
            .ToArray();

        return Task.FromResult(channels);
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
    internal static extern int NETDEV_GetLastError();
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
    public int Type;
    public int Status;
    public int StreamCount;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 68)]
    public byte[] Reserved;
}
