using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.API.Tests.Controllers.Auth.SecondFactor;

/// <summary>
/// A shared store as two replicas see it. Values go through JSON, the way a real distributed cache keeps
/// them, and expire on the given clock. <see cref="GetAsync{T}"/> and its siblings answer from a local copy
/// that never notices a later write or removal, which is what another replica's in-process copy can be:
/// only <see cref="GetFromSharedStoreAsync{T}"/> sees the current value. A write whose token is cancelled is
/// not made.
/// </summary>
internal sealed class ClockedSharedStore(FakeTimeProvider clock) : ICacheService
{
    private readonly ConcurrentDictionary<string, (string Json, DateTimeOffset ExpiresAt)> _shared = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _staleLocalCopies = new(StringComparer.Ordinal);

    /// <summary>The number of entries that have not expired.</summary>
    public int LiveEntries => _shared.Values.Count(e => e.ExpiresAt > clock.GetUtcNow());

    public Task<T?> GetFromSharedStoreAsync<T>(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(_shared.TryGetValue(key, out var entry) && entry.ExpiresAt > clock.GetUtcNow()
            ? JsonSerializer.Deserialize<T>(entry.Json)
            : default);

    public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(_staleLocalCopies.TryGetValue(key, out var json) ? JsonSerializer.Deserialize<T>(json) : default);

    public async Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default) =>
        (_staleLocalCopies.ContainsKey(key), await GetAsync<T>(key, cancellationToken));

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? expiration = null,
        CancellationToken cancellationToken = default)
    {
        var (found, value) = await TryGetAsync<T>(key, cancellationToken);
        if (found)
        {
            return value!;
        }

        var created = await factory(cancellationToken);
        await SetAsync(key, created, expiration, cancellationToken);
        return created;
    }

    public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(value);
        _shared[key] = (json, expiration is { } lifetime ? clock.GetUtcNow() + lifetime : DateTimeOffset.MaxValue);
        _staleLocalCopies.TryAdd(key, json);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _shared.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        foreach (var key in _shared.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
        {
            _shared.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }
}

/// <summary>A real mutual exclusion per key, that reports each attempt to take it.</summary>
internal sealed class KeyedLock : IDistributedLock, IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>What each attempt asked for.</summary>
    public ConcurrentQueue<(string Key, TimeSpan TimeToLive, TimeSpan Wait)> Requests { get; } = [];

    /// <summary>Released once per attempt, before the attempt waits.</summary>
    public SemaphoreSlim Attempted { get; } = new(0);

    public async Task<IAsyncDisposable?> TryAcquireAsync(
        string key,
        TimeSpan ttl,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        var gate = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        Requests.Enqueue((key, ttl, wait));
        Attempted.Release();
        return await gate.WaitAsync(wait, cancellationToken) ? new Handle(gate) : null;
    }

    public void Dispose()
    {
        Attempted.Dispose();
        foreach (var gate in _locks.Values)
        {
            gate.Dispose();
        }
    }

    private sealed class Handle(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
