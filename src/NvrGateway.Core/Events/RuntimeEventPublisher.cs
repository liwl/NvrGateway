using Microsoft.Extensions.Logging;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>同时写入内存事件缓冲，并按设备配置选择性加入 Webhook 队列。</summary>
public sealed class RuntimeEventPublisher
{
    private readonly RuntimeEventBuffer _buffer;
    private readonly WebhookQueue _webhookQueue;
    private readonly ILogger<RuntimeEventPublisher> _logger;

    public RuntimeEventPublisher(
        RuntimeEventBuffer buffer,
        WebhookQueue webhookQueue,
        ILogger<RuntimeEventPublisher> logger)
    {
        _buffer = buffer;
        _webhookQueue = webhookQueue;
        _logger = logger;
    }

    public RuntimeEvent Publish(
        string deviceId,
        NvrBrand brand,
        WebhookOptions? webhook,
        RuntimeEventType type,
        string? reason = null,
        string? vendorCode = null)
    {
        var runtimeEvent = _buffer.Append(deviceId, brand, type, reason, vendorCode);

        if (webhook is null ||
            string.IsNullOrWhiteSpace(webhook.Url) ||
            (webhook.EventTypes is { Count: > 0 } && !webhook.EventTypes.Contains(type)))
        {
            return runtimeEvent;
        }

        if (!Uri.TryCreate(webhook.Url, UriKind.Absolute, out var uri))
        {
            _logger.LogWarning("Webhook URL became invalid for device {DeviceId}", deviceId);
            return runtimeEvent;
        }

        if (!_webhookQueue.TryEnqueue(new WebhookDelivery(uri, webhook.Secret, runtimeEvent, 1)))
        {
            _logger.LogWarning("Webhook queue is full; event {EventId} was dropped", runtimeEvent.EventId);
        }

        return runtimeEvent;
    }
}
