using System.Collections.Concurrent;
using System.Text.Json;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Tests.Infrastructure;

/// <summary>
/// The one in-memory <see cref="ILocalCacheStore"/> the UI tests share. Every value is JSON
/// round-tripped with the default serializer options, exactly as <c>BrowserLocalCacheStore</c> and
/// the MAUI store do, so a caller's persisted shape is genuinely exercised and a second consumer
/// over the same store sees what the first wrote. Switches stand in for the failure modes the
/// callers guard against: an unavailable store (<see cref="IsAvailable"/>), one that reports itself
/// available but keeps nothing (<see cref="DropWrites"/>: storage full, site data blocked, private
/// mode) and one whose reads fault (<see cref="ThrowOnRead"/>). Reads and writes are counted so a
/// test can prove the store was never touched.
/// </summary>
internal sealed class FakeLocalCacheStore : ILocalCacheStore
{
    private readonly ConcurrentDictionary<string, string> _entries = new(StringComparer.Ordinal);
    private int _reads;
    private int _writes;

    public bool IsAvailable { get; set; } = true;

    /// <summary>When true, writes are accepted and discarded, so every read misses.</summary>
    public bool DropWrites { get; set; }

    /// <summary>When true, every read throws, standing in for a store that faults.</summary>
    public bool ThrowOnRead { get; set; }

    /// <summary>
    /// When true, each call yields before touching the entries, so concurrent callers genuinely
    /// interleave (the offline write queue tests). Off by default so a component under bUnit sees
    /// the store complete synchronously.
    /// </summary>
    public bool YieldOnEachCall { get; init; }

    public int ReadCount => Volatile.Read(ref _reads);

    public int WriteCount => Volatile.Read(ref _writes);

    public IReadOnlyCollection<string> Keys => [.. _entries.Keys];

    public async Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        await YieldIfAskedAsync();
        Interlocked.Increment(ref _writes);
        if (!DropWrites)
        {
            _entries[key] = JsonSerializer.Serialize(value);
        }
    }

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        await YieldIfAskedAsync();
        Interlocked.Increment(ref _reads);
        if (ThrowOnRead)
        {
            throw new InvalidOperationException("The probe store faulted.");
        }

        return Peek<T>(key);
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        await YieldIfAskedAsync();
        Interlocked.Increment(ref _writes);
        _entries.TryRemove(key, out _);
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await YieldIfAskedAsync();
        Interlocked.Increment(ref _writes);
        _entries.Clear();
    }

    /// <summary>Writes a value directly, bypassing the counters and switches (test arrangement).</summary>
    /// <typeparam name="T">The value type.</typeparam>
    public void Seed<T>(string key, T value) => _entries[key] = JsonSerializer.Serialize(value);

    /// <summary>Reads a value directly, bypassing the counters and switches (test assertion).</summary>
    /// <typeparam name="T">The value type.</typeparam>
    public T? Peek<T>(string key) =>
        _entries.TryGetValue(key, out var json) ? JsonSerializer.Deserialize<T>(json) : default;

    private async ValueTask YieldIfAskedAsync()
    {
        if (YieldOnEachCall)
        {
            await Task.Yield();
        }
    }
}

/// <summary>
/// The one in-memory <see cref="IDevicePreferences"/> double the UI tests share, for the cases the
/// shipped <see cref="InMemoryDevicePreferences"/> cannot stand in for: it reports itself persistent
/// (as the MAUI store does) and its reads can be made to fail (<see cref="GetThrows"/>).
/// </summary>
internal sealed class FakeDevicePreferences : IDevicePreferences
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

    public bool IsPersistent => true;

    /// <summary>When set, every read throws the exception it builds (a failing platform store).</summary>
    public Func<Exception>? GetThrows { get; set; }

    public Task<T> GetAsync<T>(string key, T fallback, CancellationToken cancellationToken = default)
    {
        if (GetThrows is not null)
        {
            return Task.FromException<T>(GetThrows());
        }

        return Task.FromResult(_values.TryGetValue(key, out var value) && value is T typed ? typed : fallback);
    }

    public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        _values[key] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        _values.Remove(key);
        return Task.CompletedTask;
    }
}
