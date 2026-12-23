using System.Buffers;
using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using Moq;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Tests.Caching.RedisOutage;

/// <summary>
/// The cache, lock and counter services of a host with Redis, composed through the public
/// registrations (<c>AddCaching</c>, <c>AddCommonHybridCache</c>) over a mocked connection and a
/// recording distributed cache. <see cref="Fault"/> makes every Redis command fail,
/// <see cref="Connected"/> is what the client reports, and the counts say which commands were sent.
/// </summary>
internal sealed class RedisOutageHost : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly Mock<IDatabase> _database = new();

    public RedisOutageHost(bool withMultiplexer = true, bool warm = true, RedisOutageHost? sharesStoreWith = null, bool buffered = false)
    {
        _database.DefaultValueProvider = new RedisReplies(() => Fault);
        _database.Setup(d => d.IsConnected(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).Returns(() => Connected);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        if (withMultiplexer)
        {
            var connection = new Mock<IConnectionMultiplexer>();
            connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(_database.Object);
            connection.SetupGet(c => c.IsConnected).Returns(() => Connected);
            services.AddSingleton(connection.Object);
        }

        Store = buffered
            ? new BufferedRecordingStore(() => Fault, sharesStoreWith?.Store)
            : new RecordingStore(() => Fault, sharesStoreWith?.Store);
        services.AddSingleton<IDistributedCache>(Store);
        services.AddCaching();
        services.AddCommonHybridCache();
        _provider = services.BuildServiceProvider();

        if (warm)
        {
            // The library reads its own bookkeeping entry when the cache is first resolved; done here,
            // while Redis answers, so a test's first fault comes from the command it names.
            _ = Cache;
        }
    }

    public static RedisConnectionException Down { get; } =
        new(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", innerException: null, CommandStatus.Unknown);

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));

    /// <summary>The failure of every Redis command; <see langword="null"/> while Redis answers.</summary>
    public Exception? Fault { get; set; }

    /// <summary>Whether the client reports an established connection.</summary>
    public bool Connected { get; set; } = true;

    public RecordingStore Store { get; }

    public ICacheService Cache => _provider.GetRequiredService<ICacheService>();

    /// <summary>The distributed cache the library reads, guarded by the circuit.</summary>
    public IDistributedCache GuardedStore =>
        _provider.GetRequiredKeyedService<IDistributedCache>(Infrastructure.Redis.OutageAwareDistributedCache.ServiceKey);

    public ICounterStore Counters => _provider.GetRequiredService<ICounterStore>();

    public IDistributedLock Lock => _provider.GetRequiredService<IDistributedLock>();

    public int GenerationReads => Commands(nameof(IDatabase.StringGetAsync), "hcg:");

    public int GenerationWrites => Commands(nameof(IDatabase.StringSetAsync), "hcg:");

    public int LockAttempts => Commands(nameof(IDatabase.StringSetAsync), "lock:");

    public int CounterReads => Commands(nameof(IDatabase.StringGetAsync), "ctr:");

    public int CounterResets => Commands(nameof(IDatabase.KeyDeleteAsync), "ctr:");

    /// <summary>
    /// Opens the connection's circuit through the counter store, then lets Redis answer again. No
    /// cache command has been sent when this returns.
    /// </summary>
    public async Task OpenCircuitAsync(CancellationToken cancellationToken)
    {
        Fault = Down;
        await Counters.GetAsync("opens-the-circuit", cancellationToken);
        Fault = null;
    }

    /// <summary>
    /// Makes this replica read the generation tokens <paramref name="writer"/> has written so far, each
    /// after a short round trip, as two replicas of one service do over one Redis.
    /// </summary>
    public void ReadsGenerationsOf(RedisOutageHost writer)
    {
        var tokens = writer._database.Invocations
            .Where(i => i.Method.Name == nameof(IDatabase.StringSetAsync)
                && i.Arguments[0] is RedisKey key
                && key.ToString().Contains("hcg:", StringComparison.Ordinal))
            .ToDictionary(i => i.Arguments[0]!.ToString()!, i => (RedisValue)i.Arguments[1]!, StringComparer.Ordinal);

        _database
            .Setup(d => d.StringGetAsync(It.Is<RedisKey>(k => k.ToString().Contains("hcg:", StringComparison.Ordinal)), It.IsAny<CommandFlags>()))
            .Returns(async (RedisKey key, CommandFlags _) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System);
                return Fault is { } failure ? throw failure : tokens.GetValueOrDefault(key.ToString());
            });
    }

    public void Dispose() => _provider.Dispose();

    private int Commands(string method, string segment) =>
        _database.Invocations.Count(i =>
            i.Method.Name == method
            && i.Arguments[0] is RedisKey key
            && key.ToString().Contains(segment, StringComparison.Ordinal));

    /// <summary>
    /// Answers every asynchronous command: the current fault, otherwise success (<see langword="true"/>, 1, or
    /// the type's empty value).
    /// </summary>
    private sealed class RedisReplies : LookupOrFallbackDefaultValueProvider
    {
        public RedisReplies(Func<Exception?> fault) =>
            Register(typeof(Task<>), (type, _) =>
            {
                var resultType = type.GetGenericArguments()[0];
                return typeof(RedisReplies)
                    .GetMethod(nameof(Reply), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, [fault()])!;
            });

        private static Task<T> Reply<T>(Exception? fault)
        {
            if (fault is not null)
            {
                return Task.FromException<T>(fault);
            }

            if (typeof(T) == typeof(bool))
            {
                return Task.FromResult((T)(object)true);
            }

            return typeof(T) == typeof(RedisResult)
                ? Task.FromResult((T)(object)RedisResult.Create((RedisValue)1))
                : Task.FromResult(default(T)!);
        }
    }

    /// <summary>
    /// The distributed cache: a dictionary (the other replica's when shared) that records what was sent
    /// for each caller key.
    /// </summary>
    internal class RecordingStore(Func<Exception?> fault, RecordingStore? shared = null) : IDistributedCache
    {
        private readonly ConcurrentDictionary<string, byte[]> _entries = shared?._entries ?? new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _arraysExchanged = new();
        private readonly ConcurrentQueue<(string Command, string Key)> _sent = new();

        /// <summary>When set, a read is recorded and then waits for it.</summary>
        public Task? ReadGate { get; set; }

        /// <summary>The caller keys that went through the array members rather than the buffer ones.</summary>
        public IReadOnlyCollection<string> ArraysExchanged => [.. _arraysExchanged.Where(k => k.Contains("hc:", StringComparison.Ordinal))];

        public int Reads(string key) => Count("get", key);

        public int Writes(string key) => Count("set", key);

        public int Removals(string key) => Count("remove", key);

        public byte[]? Get(string key) => throw new NotSupportedException();

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
        {
            _arraysExchanged.Enqueue(key);
            return ReadAsync(key, token);
        }

        protected async Task<byte[]?> ReadAsync(string key, CancellationToken token)
        {
            Send("get", key);
            if (ReadGate is { } gate)
            {
                await gate.WaitAsync(token);
            }

            return _entries.TryGetValue(key, out var bytes) ? bytes : null;
        }

        public void Refresh(string key) => throw new NotSupportedException();

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key) => throw new NotSupportedException();

        public async Task RemoveAsync(string key, CancellationToken token = default)
        {
            await Task.CompletedTask;
            Send("remove", key);
            _entries.TryRemove(key, out _);
        }

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw new NotSupportedException();

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            _arraysExchanged.Enqueue(key);
            return WriteAsync(key, value);
        }

        protected async Task WriteAsync(string key, byte[] value)
        {
            await Task.CompletedTask;
            Send("set", key);
            _entries[key] = value;
        }

        private void Send(string command, string key)
        {
            _sent.Enqueue((command, key));
            if (fault() is { } failure)
            {
                throw failure;
            }
        }

        // The library reads its own bookkeeping keys as well, so only the caller's keys are counted.
        private int Count(string command, string key) =>
            _sent.Count(s => s.Command == command && s.Key.Contains(key, StringComparison.Ordinal));
    }

    /// <summary>The same store with the buffer interface the real Redis cache implements.</summary>
    private sealed class BufferedRecordingStore(Func<Exception?> fault, RecordingStore? shared)
        : RecordingStore(fault, shared), IBufferDistributedCache
    {
        public bool TryGet(string key, IBufferWriter<byte> destination) => throw new NotSupportedException();

        public async ValueTask<bool> TryGetAsync(string key, IBufferWriter<byte> destination, CancellationToken token = default)
        {
            if (await ReadAsync(key, token) is not { } bytes)
            {
                return false;
            }

            destination.Write(bytes);
            return true;
        }

        public void Set(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options) => throw new NotSupportedException();

        public ValueTask SetAsync(
            string key,
            ReadOnlySequence<byte> value,
            DistributedCacheEntryOptions options,
            CancellationToken token = default) =>
            new(WriteAsync(key, value.ToArray()));
    }
}
