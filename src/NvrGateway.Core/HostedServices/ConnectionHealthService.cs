using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NvrGateway.Core;

/// <summary>扫描到期会话，安排轻量保活探测和自动重连。</summary>
public sealed class ConnectionHealthService : BackgroundService
{
    private readonly SessionManager _sessions;
    private readonly ILogger<ConnectionHealthService> _logger;

    public ConnectionHealthService(
        SessionManager sessions,
        GatewayOptions options,
        ILogger<ConnectionHealthService> logger)
    {
        _sessions = sessions;
        _ = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            var probeSessions = new List<RuntimeSession>();

            foreach (var session in _sessions.RuntimeSessions)
            {
                if (_sessions.IsReconnectDue(session, now))
                {
                    _sessions.QueueReconnect(session);
                }

                if (_sessions.TryScheduleProbe(session, now))
                {
                    probeSessions.Add(session);
                }
            }

            // 探测操作只交换控制数据；并发上限避免千台设备同一秒压向网络和 SDK。
            await Parallel.ForEachAsync(
                probeSessions,
                new ParallelOptions
                {
                    CancellationToken = stoppingToken,
                    MaxDegreeOfParallelism = 50
                },
                async (session, cancellationToken) =>
                {
                    try
                    {
                        await _sessions.ProbeAsync(session, cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogDebug(
                            exception,
                            "Health probe raised an error for device {DeviceId}",
                            session.DeviceId);
                    }
                });

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}
