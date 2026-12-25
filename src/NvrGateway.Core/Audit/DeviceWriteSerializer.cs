using System.Collections.Concurrent;

namespace NvrGateway.Core;

/// <summary>
/// 同一设备的写请求进程内串行闸门；不同设备互不阻塞，空闲条目自动回收。
/// 只用于兼容接口的写命令，不影响连接保活、通道刷新和事件处理。
/// </summary>
public sealed class DeviceWriteSerializer
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int References;
        public bool Retired;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>由设备地址和端口生成串行键，主机名不区分大小写。</summary>
    public static string DeviceKey(string host, int port)
        => $"{host.Trim().ToLowerInvariant()}:{port}";

    public async Task<IDisposable> AcquireAsync(string deviceKey, CancellationToken cancellationToken)
    {
        var entry = Rent(deviceKey);
        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
        }
        catch
        {
            Return(deviceKey, entry);
            throw;
        }

        return new Lease(this, deviceKey, entry);
    }

    private Entry Rent(string deviceKey)
    {
        while (true)
        {
            var entry = _entries.GetOrAdd(deviceKey, static _ => new Entry());
            lock (entry)
            {
                if (entry.Retired)
                {
                    continue;
                }

                entry.References++;
                return entry;
            }
        }
    }

    private void Return(string deviceKey, Entry entry)
    {
        lock (entry)
        {
            entry.References--;
            if (entry.References > 0)
            {
                return;
            }

            entry.Retired = true;
            _entries.TryRemove(new KeyValuePair<string, Entry>(deviceKey, entry));
            entry.Gate.Dispose();
        }
    }

    private sealed class Lease : IDisposable
    {
        private readonly DeviceWriteSerializer _owner;
        private readonly string _deviceKey;
        private readonly Entry _entry;
        private int _disposed;

        public Lease(DeviceWriteSerializer owner, string deviceKey, Entry entry)
        {
            _owner = owner;
            _deviceKey = deviceKey;
            _entry = entry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _entry.Gate.Release();
            _owner.Return(_deviceKey, _entry);
        }
    }
}
