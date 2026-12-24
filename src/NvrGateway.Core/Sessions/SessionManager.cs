using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>
/// 管理当前进程中的临时设备会话，负责状态机、重连调度、健康检查和通道快照。
/// 所有状态均为内存状态，进程重启后不会恢复。
/// </summary>
public sealed class SessionManager
{
    private readonly ConcurrentDictionary<string, RuntimeSession> _sessions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly GatewayOptions _options;
    private readonly RuntimeIdentity _identity;
    private readonly EphemeralSecretProtector _secretProtector;
    private readonly INvrAdapterFactory _adapterFactory;
    private readonly ConnectionCommandQueue _commandQueue;
    private readonly RuntimeEventPublisher _events;
    private readonly ILogger<SessionManager> _logger;

    public SessionManager(
        GatewayOptions options,
        RuntimeIdentity identity,
        EphemeralSecretProtector secretProtector,
        INvrAdapterFactory adapterFactory,
        ConnectionCommandQueue commandQueue,
        RuntimeEventPublisher events,
        ILogger<SessionManager> logger)
    {
        _options = options;
        _identity = identity;
        _secretProtector = secretProtector;
        _adapterFactory = adapterFactory;
        _commandQueue = commandQueue;
        _events = events;
        _logger = logger;

        // 厂商回调发生在原生线程，先切换到线程池，再更新网关状态并发布断线通知。
        _adapterFactory.ConnectionStateChanged += OnAdapterConnectionStateChanged;
    }

    public int Count => _sessions.Count;

    internal IReadOnlyCollection<RuntimeSession> RuntimeSessions
        => _sessions.Values.ToArray();

    public CreateConnectionResponse Create(CreateConnectionRequest request)
    {
        Validate(request);

        if (_sessions.Count >= _options.MaxSessions)
        {
            throw new GatewayException(
                StatusCodes.Status429TooManyRequests,
                "CAPACITY_LIMIT_REACHED",
                "The runtime connection capacity has been reached.");
        }

        if (_sessions.TryGetValue(request.DeviceId, out var existing))
        {
            if (Matches(existing, request))
            {
                lock (existing.Sync)
                {
                    return new CreateConnectionResponse(
                        _identity.InstanceId,
                        existing.DeviceId,
                        existing.Brand,
                        existing.State,
                        existing.StateChangedAt);
                }
            }

            throw new GatewayException(
                StatusCodes.Status409Conflict,
                "CONNECTION_DEVICE_ID_CONFLICT",
                "The deviceId is already used by another runtime connection.",
                new { request.DeviceId });
        }

        var protectedPassword = _secretProtector.Protect(request.Password);
        var session = new RuntimeSession(
            request,
            protectedPassword,
            CloneAndValidatePolling(request.ChannelPolling),
            CloneAndValidateWebhook(request.Webhook));

        if (!_sessions.TryAdd(request.DeviceId, session))
        {
            session.Dispose();
            return Create(request);
        }

        _events.Publish(
            session.DeviceId,
            session.Brand,
            session.Webhook,
            RuntimeEventType.ConnectionAccepted);

        if (!_commandQueue.TryEnqueue(session))
        {
            _sessions.TryRemove(session.DeviceId, out _);
            session.Dispose();
            throw new GatewayException(
                StatusCodes.Status503ServiceUnavailable,
                "COMMAND_QUEUE_FULL",
                "The connection command queue is full.");
        }

        return new CreateConnectionResponse(
            _identity.InstanceId,
            session.DeviceId,
            session.Brand,
            session.State,
            session.StateChangedAt);
    }

    public async Task<IReadOnlyList<ConnectionStatusResponse>> GetAllAsync(
        CancellationToken cancellationToken)
    {
        var result = new List<ConnectionStatusResponse>(_sessions.Count);

        foreach (var session in _sessions.Values.OrderBy(item => item.DeviceId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(GetStatusSnapshot(session));
        }

        await Task.CompletedTask;
        return result;
    }

    public ConnectionStatusResponse Get(string deviceId)
        => GetStatusSnapshot(GetSession(deviceId));

    public async Task DeleteAsync(
        string deviceId,
        CancellationToken cancellationToken)
    {
        var session = GetSession(deviceId);

        await session.OperationGate.WaitAsync(cancellationToken);
        try
        {
            lock (session.Sync)
            {
                if (session.Removed)
                {
                    return;
                }

                session.Removed = true;
                session.State = ConnectionState.Disconnecting;
                session.StateChangedAt = DateTimeOffset.UtcNow;
                session.NextReconnectAt = null;
                session.NextPollingAt = DateTimeOffset.MaxValue;
            }

            if (session.AdapterSessionToken is not null)
            {
                await _adapterFactory
                    .Get(session.Brand)
                    .LogoutAsync(session.AdapterSessionToken, cancellationToken);
            }

            _events.Publish(
                session.DeviceId,
                session.Brand,
                session.Webhook,
                RuntimeEventType.DeviceRemoved);
        }
        finally
        {
            session.OperationGate.Release();
        }

        _sessions.TryRemove(session.DeviceId, out _);
        session.Dispose();
    }

    public void Reconnect(string deviceId)
    {
        var session = GetSession(deviceId);

        lock (session.Sync)
        {
            if (session.Removed ||
                session.State == ConnectionState.Disconnecting)
            {
                throw new GatewayException(
                    StatusCodes.Status409Conflict,
                    "CONNECTION_INVALID_STATE",
                    "The connection is being removed.");
            }

            session.NextReconnectAt = DateTimeOffset.UtcNow;
            session.State = ConnectionState.Reconnecting;
            session.StateChangedAt = DateTimeOffset.UtcNow;
        }

        EnqueueOrThrow(session);
    }

    public ChannelSnapshotResponse GetChannels(string deviceId)
    {
        var session = GetSession(deviceId);

        lock (session.Sync)
        {
            return CreateChannelSnapshot(session);
        }
    }

    public async Task<ChannelSnapshotResponse> RefreshChannelsAsync(
        string deviceId,
        CancellationToken cancellationToken)
    {
        var session = GetSession(deviceId);

        await session.OperationGate.WaitAsync(cancellationToken);
        try
        {
            string? token;

            lock (session.Sync)
            {
                if (session.State != ConnectionState.Online ||
                    session.AdapterSessionToken is null)
                {
                    throw new GatewayException(
                        StatusCodes.Status409Conflict,
                        "CONNECTION_NOT_ONLINE",
                        "The device must be online before channels can be refreshed.");
                }

                token = session.AdapterSessionToken;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.OperationTimeoutSeconds)));

            try
            {
                var channels = await _adapterFactory
                    .Get(session.Brand)
                    .GetChannelsAsync(token, session.Host, timeout.Token);

                lock (session.Sync)
                {
                    session.Channels = channels.ToArray();
                    session.RefreshStatus = ChannelRefreshStatus.Success;
                    session.LastRefreshedAt = DateTimeOffset.UtcNow;
                    session.LastRefreshError = null;
                    return CreateChannelSnapshot(session);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                var error = new ConnectionError(
                    "VENDOR_OPERATION_TIMEOUT",
                    "The channel refresh timed out.");

                lock (session.Sync)
                {
                    session.RefreshStatus = ChannelRefreshStatus.Failed;
                    session.LastRefreshError = error;
                }

                throw new GatewayException(
                    StatusCodes.Status504GatewayTimeout,
                    error.Code,
                    error.Message);
            }
            catch (GatewayException)
            {
                throw;
            }
            catch (Exception exception)
            {
                var error = new ConnectionError(
                    "VENDOR_OPERATION_FAILED",
                    "The channel refresh failed.");

                lock (session.Sync)
                {
                    session.RefreshStatus = ChannelRefreshStatus.Failed;
                    session.LastRefreshError = error;
                }

                _logger.LogWarning(
                    exception,
                    "Channel refresh failed for device {DeviceId}",
                    session.DeviceId);

                throw new GatewayException(
                    StatusCodes.Status502BadGateway,
                    error.Code,
                    error.Message);
            }
        }
        finally
        {
            session.OperationGate.Release();
        }
    }

    public ConnectionStatusResponse UpdatePolling(
        string deviceId,
        UpdateChannelPollingRequest request)
    {
        var session = GetSession(deviceId);
        var polling = CloneAndValidatePolling(
            new ChannelPollingOptions
            {
                Enabled = request.Enabled,
                IntervalSeconds = request.IntervalSeconds,
                StaleAfterSeconds = request.StaleAfterSeconds
            });

        lock (session.Sync)
        {
            session.Polling = polling;
            session.NextPollingAt = polling.Enabled
                ? DateTimeOffset.UtcNow.AddSeconds(polling.IntervalSeconds)
                : DateTimeOffset.MaxValue;
        }

        return GetStatusSnapshot(session);
    }

    internal async Task ConnectFromQueueAsync(
        RuntimeSession session,
        CancellationToken cancellationToken)
    {
        try
        {
            if (session.Removed)
            {
                return;
            }

            await session.OperationGate.WaitAsync(cancellationToken);
            try
            {
                if (session.Removed)
                {
                    return;
                }

                var wasEverOnline = session.HasEverBeenOnline;
                string? oldToken;

                lock (session.Sync)
                {
                    oldToken = session.AdapterSessionToken;
                    session.AdapterSessionToken = null;
                    session.State = session.RetryCount == 0 && !wasEverOnline
                        ? ConnectionState.Connecting
                        : ConnectionState.Reconnecting;
                    session.StateChangedAt = DateTimeOffset.UtcNow;
                    session.NextReconnectAt = null;
                }

                var adapter = _adapterFactory.Get(session.Brand);

                if (oldToken is not null)
                {
                    try
                    {
                        await adapter.LogoutAsync(oldToken, cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogDebug(
                            exception,
                            "Logout before reconnect failed for device {DeviceId}",
                            session.DeviceId);
                    }
                }

                var password = _secretProtector.Unprotect(session.Password);

                try
                {
                    var result = await adapter.LoginAsync(
                        new AdapterConnectionRequest(
                            session.DeviceId,
                            session.Brand,
                            session.Host,
                            session.Port,
                            session.Username,
                            password),
                        cancellationToken);

                    if (result.Success && result.SessionToken is not null)
                    {
                        lock (session.Sync)
                        {
                            session.AdapterSessionToken = result.SessionToken;
                            session.State = ConnectionState.Online;
                            session.StateChangedAt = DateTimeOffset.UtcNow;
                            session.LastOnlineAt = session.StateChangedAt;
                            session.LastError = null;
                            session.RetryCount = 0;
                            session.ConsecutiveHealthFailures = 0;
                            session.NextReconnectAt = null;
                            session.HasEverBeenOnline = true;
                            session.NextHealthCheckAt = DateTimeOffset.UtcNow.AddSeconds(
                                Math.Max(1, _options.HealthCheckIntervalSeconds));
                            session.NextPollingAt = session.Polling.Enabled
                                ? DateTimeOffset.UtcNow.AddSeconds(session.Polling.IntervalSeconds)
                                : DateTimeOffset.MaxValue;
                        }

                        _events.Publish(
                            session.DeviceId,
                            session.Brand,
                            session.Webhook,
                            wasEverOnline
                                ? RuntimeEventType.DeviceRecovered
                                : RuntimeEventType.DeviceOnline);
                        return;
                    }

                    HandleLoginFailure(session, result);
                }
                finally
                {
                    password = string.Empty;
                }
            }
            finally
            {
                session.OperationGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var error = new ConnectionError(
                "VENDOR_OPERATION_FAILED",
                "The vendor login operation failed.");

            lock (session.Sync)
            {
                session.LastError = error;
                ScheduleReconnectLocked(session, error);
            }

            _events.Publish(
                session.DeviceId,
                session.Brand,
                session.Webhook,
                session.HasEverBeenOnline
                    ? RuntimeEventType.DeviceDisconnected
                    : RuntimeEventType.ConnectionFailed,
                error.Message,
                error.VendorCode);

            _logger.LogWarning(
                exception,
                "Connection attempt failed for device {DeviceId}",
                session.DeviceId);
        }
        finally
        {
            Interlocked.Exchange(ref session.CommandQueued, 0);
        }
    }

    internal async Task ProbeAsync(
        RuntimeSession session,
        CancellationToken cancellationToken)
    {
        await session.OperationGate.WaitAsync(cancellationToken);
        try
        {
            string? token;

            lock (session.Sync)
            {
                if (session.Removed ||
                    session.State != ConnectionState.Online ||
                    session.AdapterSessionToken is null)
                {
                    return;
                }

                token = session.AdapterSessionToken;
            }

            var result = await _adapterFactory
                .Get(session.Brand)
                .ProbeAsync(token, session.Host, cancellationToken);

            if (result.Online)
            {
                lock (session.Sync)
                {
                    session.ConsecutiveHealthFailures = 0;
                }

                return;
            }

            var becameOffline = false;
            string? tokenToRelease = null;

            lock (session.Sync)
            {
                session.ConsecutiveHealthFailures++;

                if (session.ConsecutiveHealthFailures >=
                    Math.Max(1, _options.HealthFailureThreshold))
                {
                    session.LastError = result.Error;
                    tokenToRelease = session.AdapterSessionToken;
                    ScheduleReconnectLocked(session, result.Error);
                    becameOffline = true;
                }
            }

            if (becameOffline)
            {
                // 即使设备已经断网，Logout 仍会释放 SDK 本地登录句柄，避免长期重连泄漏。
                if (tokenToRelease is not null)
                {
                    try
                    {
                        await _adapterFactory
                            .Get(session.Brand)
                            .LogoutAsync(tokenToRelease, cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogDebug(
                            exception,
                            "Logout after probe failure failed for device {DeviceId}",
                            session.DeviceId);
                    }
                }

                _events.Publish(
                    session.DeviceId,
                    session.Brand,
                    session.Webhook,
                    RuntimeEventType.DeviceDisconnected,
                    result.Error?.Message,
                    result.Error?.VendorCode);
            }
        }
        finally
        {
            session.OperationGate.Release();
        }
    }

    internal bool IsReconnectDue(RuntimeSession session, DateTimeOffset now)
    {
        lock (session.Sync)
        {
            return !session.Removed &&
                   session.NextReconnectAt is not null &&
                   session.NextReconnectAt <= now &&
                   session.State is ConnectionState.Offline
                       or ConnectionState.Reconnecting
                       or ConnectionState.AuthenticationFailed
                       or ConnectionState.Faulted;
        }
    }

    internal void QueueReconnect(RuntimeSession session)
        => _commandQueue.TryEnqueue(session);

    internal bool TryScheduleProbe(
        RuntimeSession session,
        DateTimeOffset now)
    {
        lock (session.Sync)
        {
            if (session.Removed ||
                session.State != ConnectionState.Online ||
                session.NextHealthCheckAt > now)
            {
                return false;
            }

            session.NextHealthCheckAt = now.AddSeconds(
                Math.Max(1, _options.HealthCheckIntervalSeconds));
            return true;
        }
    }

    internal bool TrySchedulePolling(
        RuntimeSession session,
        DateTimeOffset now)
    {
        lock (session.Sync)
        {
            if (session.Removed ||
                !session.Polling.Enabled ||
                session.State != ConnectionState.Online ||
                session.NextPollingAt > now)
            {
                return false;
            }

            session.NextPollingAt = now.AddSeconds(session.Polling.IntervalSeconds);
            return true;
        }
    }

    private void HandleLoginFailure(
        RuntimeSession session,
        AdapterLoginResult result)
    {
        var error = result.Error ?? new ConnectionError(
            "VENDOR_OPERATION_FAILED",
            "The vendor rejected the login operation.");

        RuntimeEventType eventType;

        lock (session.Sync)
        {
            session.LastError = error;
            session.StateChangedAt = DateTimeOffset.UtcNow;
            session.AdapterSessionToken = null;

            if (result.AuthenticationFailed)
            {
                session.RetryCount++;
                session.State = ConnectionState.AuthenticationFailed;
                session.NextReconnectAt = DateTimeOffset.UtcNow.AddMinutes(5);
                eventType = RuntimeEventType.AuthenticationFailed;
            }
            else
            {
                ScheduleReconnectLocked(session, error);
                eventType = session.HasEverBeenOnline
                    ? RuntimeEventType.DeviceDisconnected
                    : RuntimeEventType.ConnectionFailed;
            }
        }

        _events.Publish(
            session.DeviceId,
            session.Brand,
            session.Webhook,
            eventType,
            error.Message,
            error.VendorCode);
    }

    private static void ScheduleReconnectLocked(
        RuntimeSession session,
        ConnectionError? error,
        bool clearAdapterToken = true)
    {
        session.RetryCount++;
        session.State = ConnectionState.Offline;
        session.StateChangedAt = DateTimeOffset.UtcNow;
        session.LastError = error;
        if (clearAdapterToken)
        {
            session.AdapterSessionToken = null;
        }
        session.NextPollingAt = DateTimeOffset.MaxValue;

        var baseDelay = session.RetryCount switch
        {
            <= 1 => 1,
            2 => 2,
            3 => 5,
            4 => 10,
            5 => 20,
            6 => 30,
            _ => 60
        };

        var jitter = 0.8 + (Random.Shared.NextDouble() * 0.4);
        session.NextReconnectAt = DateTimeOffset.UtcNow.AddSeconds(baseDelay * jitter);
    }

    private void OnAdapterConnectionStateChanged(AdapterConnectionNotification notification)
    {
        ThreadPool.QueueUserWorkItem(
            _ => ApplyAdapterConnectionStateChanged(notification));
    }

    private void ApplyAdapterConnectionStateChanged(AdapterConnectionNotification notification)
    {
        RuntimeSession? matchedSession = null;

        // 原生断线事件很少发生；遍历最多 1200 个内存会话比维护第二套易失索引更可靠。
        foreach (var candidate in _sessions.Values)
        {
            lock (candidate.Sync)
            {
                if (candidate.AdapterSessionToken == notification.SessionToken)
                {
                    matchedSession = candidate;
                    break;
                }
            }
        }

        if (matchedSession is null)
        {
            return;
        }

        RuntimeEventType? eventType = null;
        ConnectionError? error = null;

        lock (matchedSession.Sync)
        {
            // 会话可能已在回调排队期间被删除或换成了新的登录句柄。
            if (matchedSession.Removed ||
                matchedSession.AdapterSessionToken != notification.SessionToken)
            {
                return;
            }

            if (!notification.Online && matchedSession.State == ConnectionState.Online)
            {
                error = new ConnectionError(
                    "VENDOR_CONNECTION_LOST",
                    "The vendor SDK reported that the device connection was lost.",
                    notification.VendorCode);
                matchedSession.ConsecutiveHealthFailures = _options.HealthFailureThreshold;
                // 保留 token，让重连工作线程先释放对应的原生登录句柄。
                ScheduleReconnectLocked(matchedSession, error, clearAdapterToken: false);
                eventType = RuntimeEventType.DeviceDisconnected;
            }
            else if (notification.Online &&
                     matchedSession.State is ConnectionState.Offline or ConnectionState.Reconnecting)
            {
                matchedSession.State = ConnectionState.Online;
                matchedSession.StateChangedAt = DateTimeOffset.UtcNow;
                matchedSession.LastOnlineAt = matchedSession.StateChangedAt;
                matchedSession.LastError = null;
                matchedSession.RetryCount = 0;
                matchedSession.ConsecutiveHealthFailures = 0;
                matchedSession.NextReconnectAt = null;
                matchedSession.NextHealthCheckAt = DateTimeOffset.UtcNow.AddSeconds(
                    Math.Max(1, _options.HealthCheckIntervalSeconds));
                matchedSession.NextPollingAt = matchedSession.Polling.Enabled
                    ? DateTimeOffset.UtcNow.AddSeconds(matchedSession.Polling.IntervalSeconds)
                    : DateTimeOffset.MaxValue;
                eventType = RuntimeEventType.DeviceRecovered;
            }
        }

        if (eventType is not null)
        {
            _events.Publish(
                matchedSession.DeviceId,
                matchedSession.Brand,
                matchedSession.Webhook,
                eventType.Value,
                error?.Message,
                notification.VendorCode);
        }
    }

    private ConnectionStatusResponse GetStatusSnapshot(RuntimeSession session)
    {
        lock (session.Sync)
        {
            return new ConnectionStatusResponse(
                _identity.InstanceId,
                session.DeviceId,
                session.Brand,
                new ConnectionEndpoint(session.Host, session.Port),
                session.State,
                session.StateChangedAt,
                session.LastOnlineAt,
                session.RetryCount,
                session.LastError,
                ClonePolling(session.Polling));
        }
    }

    private ChannelSnapshotResponse CreateChannelSnapshot(RuntimeSession session)
    {
        var isStale = session.LastRefreshedAt is null ||
                      DateTimeOffset.UtcNow - session.LastRefreshedAt >
                      TimeSpan.FromSeconds(session.Polling.StaleAfterSeconds);

        return new ChannelSnapshotResponse(
            _identity.InstanceId,
            session.DeviceId,
            session.RefreshStatus,
            session.LastRefreshedAt,
            isStale,
            session.Channels.Count,
            session.Channels.ToArray(),
            session.LastRefreshError);
    }

    private RuntimeSession GetSession(string deviceId)
    {
        if (!_sessions.TryGetValue(deviceId, out var session))
        {
            throw new GatewayException(
                StatusCodes.Status404NotFound,
                "CONNECTION_NOT_FOUND",
                "The runtime connection does not exist.",
                new { deviceId });
        }

        return session;
    }

    private bool Matches(
        RuntimeSession existing,
        CreateConnectionRequest request)
    {
        if (existing.Brand != request.Brand ||
            !existing.Host.Equals(request.Host, StringComparison.OrdinalIgnoreCase) ||
            existing.Port != request.Port ||
            !existing.Username.Equals(request.Username, StringComparison.Ordinal))
        {
            return false;
        }

        var existingPassword = _secretProtector.Unprotect(existing.Password);

        try
        {
            return existingPassword.Equals(request.Password, StringComparison.Ordinal);
        }
        finally
        {
            existingPassword = string.Empty;
        }
    }

    private void EnqueueOrThrow(RuntimeSession session)
    {
        if (!_commandQueue.TryEnqueue(session))
        {
            throw new GatewayException(
                StatusCodes.Status503ServiceUnavailable,
                "COMMAND_QUEUE_FULL",
                "The connection command queue is full.");
        }
    }

    private void Validate(CreateConnectionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceId) ||
            request.DeviceId.Length > 128 ||
            request.DeviceId.Any(character =>
                !(char.IsLetterOrDigit(character) ||
                  character is '-' or '_' or '.' or ':')))
        {
            throw new GatewayException(
                StatusCodes.Status400BadRequest,
                "VALIDATION_ERROR",
                "deviceId must be 1 to 128 characters and contain only letters, numbers, dash, underscore, dot, or colon.");
        }

        if (string.IsNullOrWhiteSpace(request.Host) ||
            request.Host.Length > 255)
        {
            throw new GatewayException(
                StatusCodes.Status400BadRequest,
                "VALIDATION_ERROR",
                "host is required and must not exceed 255 characters.");
        }

        if (request.Port is < 1 or > 65535)
        {
            throw new GatewayException(
                StatusCodes.Status400BadRequest,
                "VALIDATION_ERROR",
                "port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(request.Username) ||
            string.IsNullOrEmpty(request.Password))
        {
            throw new GatewayException(
                StatusCodes.Status400BadRequest,
                "VALIDATION_ERROR",
                "username and password are required.");
        }
    }

    private ChannelPollingOptions CloneAndValidatePolling(
        ChannelPollingOptions? options)
    {
        var polling = options is null
            ? new ChannelPollingOptions()
            : ClonePolling(options);

        if (polling.IntervalSeconds < _options.MinimumPollingIntervalSeconds)
        {
            throw new GatewayException(
                StatusCodes.Status400BadRequest,
                "VALIDATION_ERROR",
                $"channelPolling.intervalSeconds must be at least {_options.MinimumPollingIntervalSeconds}.");
        }

        if (polling.StaleAfterSeconds < polling.IntervalSeconds)
        {
            throw new GatewayException(
                StatusCodes.Status400BadRequest,
                "VALIDATION_ERROR",
                "channelPolling.staleAfterSeconds must be greater than or equal to intervalSeconds.");
        }

        return polling;
    }

    private static ChannelPollingOptions ClonePolling(
        ChannelPollingOptions source)
        => new()
        {
            Enabled = source.Enabled,
            IntervalSeconds = source.IntervalSeconds,
            StaleAfterSeconds = source.StaleAfterSeconds
        };

    private static WebhookOptions? CloneAndValidateWebhook(WebhookOptions? source)
    {
        if (source is null)
        {
            return null;
        }

        if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps &&
             uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new GatewayException(
                StatusCodes.Status400BadRequest,
                "WEBHOOK_CONFIGURATION_INVALID",
                "webhook.url must be an absolute HTTP or HTTPS URL.");
        }

        return new WebhookOptions
        {
            Url = uri.ToString(),
            Secret = source.Secret,
            EventTypes = source.EventTypes?.Distinct().ToList()
        };
    }
}
