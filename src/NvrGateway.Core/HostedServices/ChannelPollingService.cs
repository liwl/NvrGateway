using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NvrGateway.Core;

/// <summary>仅为显式启用轮询的设备定时刷新通道状态；默认不会启动设备级刷新。</summary>
public sealed class ChannelPollingService : BackgroundService
{
    private readonly SessionManager _sessions;
    private readonly ILogger<ChannelPollingService> _logger;
    private readonly SemaphoreSlim _concurrency;

    public ChannelPollingService(
        SessionManager sessions,
        GatewayOptions options,
        ILogger<ChannelPollingService> logger)
    {
        _sessions = sessions;
        _logger = logger;
        _concurrency = new SemaphoreSlim(
            Math.Max(1, options.ChannelRefreshConcurrency),
            Math.Max(1, options.ChannelRefreshConcurrency));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;

            foreach (var session in _sessions.RuntimeSessions)
            {
                if (!_sessions.TrySchedulePolling(session, now) || !_concurrency.Wait(0))
                {
                    continue;
                }

                // 单次刷新自行释放并发令牌，不等待它可避免扫描循环被慢设备阻塞。
                _ = RefreshAsync(session, stoppingToken);
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    private async Task RefreshAsync(RuntimeSession session, CancellationToken cancellationToken)
    {
        try
        {
            await _sessions.RefreshChannelsAsync(session.DeviceId, cancellationToken);
        }
        catch (GatewayException exception)
        {
            _logger.LogDebug(
                exception,
                "Scheduled channel refresh failed for device {DeviceId}",
                session.DeviceId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 主机停止属于正常取消，不记录为设备故障。
        }
        finally
        {
            _concurrency.Release();
        }
    }
}
