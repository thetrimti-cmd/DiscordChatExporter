using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using AsyncKeyedLock;

namespace DiscordChatExporter.Core.Discord;

internal sealed class DiscoveryCache<T>(TimeSpan lifetime, int capacity = 4096)
{
    private readonly ConcurrentDictionary<string, (long Expires, T Value)> _entries = new();
    private readonly AsyncKeyedLocker<string> _locks = new();

    public async ValueTask<T> GetAsync(string key, Func<ValueTask<T>> load, CancellationToken ct)
    {
        using var lease = await _locks.LockAsync(key, ct);
        if (_entries.TryGetValue(key, out var hit) && hit.Expires > Environment.TickCount64)
            return hit.Value;

        var value = await load();
        ct.ThrowIfCancellationRequested();
        if (_entries.Count >= capacity)
            _entries.Clear();
        _entries[key] = (Environment.TickCount64 + (long)lifetime.TotalMilliseconds, value);
        return value;
    }
}
