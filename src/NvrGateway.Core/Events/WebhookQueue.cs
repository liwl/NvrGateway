using System.Threading.Channels;
using NvrGateway.Contracts;

namespace NvrGateway.Core;

/// <summary>一次待投递的 Webhook；Attempt 从 1 开始计数。</summary>
public sealed record WebhookDelivery(Uri Target, string? Secret, RuntimeEvent Event, int Attempt);

/// <summary>
/// 有界 Webhook 队列。事件发布者不等待网络请求，从而不阻塞设备 SDK 回调线程。
/// </summary>
public sealed class WebhookQueue
{
    private readonly Channel<WebhookDelivery> _channel;

    public WebhookQueue(GatewayOptions options)
    {
        _channel = Channel.CreateBounded<WebhookDelivery>(
            new BoundedChannelOptions(Math.Max(1, options.WebhookQueueCapacity))
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false
            });
    }

    public ChannelReader<WebhookDelivery> Reader => _channel.Reader;

    public bool TryEnqueue(WebhookDelivery delivery) => _channel.Writer.TryWrite(delivery);
}
