using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NvrGateway.Core;

/// <summary>使用固定数量的 Worker 消费登录与重连命令，限制同时进入厂商 SDK 的连接数。</summary>
public sealed class ConnectionCommandService : BackgroundService
{
    private readonly ConnectionCommandQueue _queue;
    private readonly SessionManager _sessions;
    private readonly GatewayOptions _options;
    private readonly ILogger<ConnectionCommandService> _logger;

    public ConnectionCommandService(
        ConnectionCommandQueue queue,
        SessionManager sessions,
        GatewayOptions options,
        ILogger<ConnectionCommandService> logger)
    {
        _queue = queue;
        _sessions = sessions;
        _options = options;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = Enumerable.Range(0, Math.Max(1, _options.ConnectionWorkers))
            .Select(_ => RunWorkerAsync(stoppingToken));
        return Task.WhenAll(workers);
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        await foreach (var session in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await _sessions.ConnectFromQueueAsync(session, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Unhandled connection command error for device {DeviceId}",
                    session.DeviceId);
            }
        }
    }
}
