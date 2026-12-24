using System.Threading.Channels;

namespace NvrGateway.Core;

/// <summary>连接和重连命令的有界队列，同一会话在任意时刻最多排队一次。</summary>
public sealed class ConnectionCommandQueue
{
    private readonly Channel<RuntimeSession> _channel;

    public ConnectionCommandQueue(GatewayOptions options)
    {
        _channel = Channel.CreateBounded<RuntimeSession>(
            new BoundedChannelOptions(Math.Max(1, options.CommandQueueCapacity))
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false
            });
    }

    internal ChannelReader<RuntimeSession> Reader => _channel.Reader;

    internal bool TryEnqueue(RuntimeSession session)
    {
        if (Interlocked.Exchange(ref session.CommandQueued, 1) == 1)
        {
            return true;
        }

        if (_channel.Writer.TryWrite(session))
        {
            return true;
        }

        Interlocked.Exchange(ref session.CommandQueued, 0);
        return false;
    }
}
