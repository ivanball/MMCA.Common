using AwesomeAssertions;
using MMCA.Common.Application.Auth;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Tests.Caching.RedisOutage;

/// <summary>
/// While the client is disconnected, one fault makes cache reads, generation-token reads and lock
/// attempts fail at once for the circuit's window instead of each waiting out the client timeout, one
/// caller probes when the window has passed, and the counter store shares the same circuit. While the
/// client is connected, every command is sent.
/// </summary>
public sealed class RedisOutageReadTests
{
    private const string Markers = "user:deleted:";

    private static RedisServerException ErrorReply { get; } = new(RedisErrorKind.WrongType, CommandFlags.None, "WRONGTYPE");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SharedRead_AfterAFault_IsAMissWithoutReachingRedis()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };

        (await ReadMarkerAsync(host, 1)).Should().BeNull();
        host.Time.Advance(TimeSpan.FromSeconds(9));
        (await ReadMarkerAsync(host, 2)).Should().BeNull();
        (await ReadMarkerAsync(host, 3)).Should().BeNull();

        host.Store.Reads(Markers).Should().Be(1, "only the read that faulted may wait on Redis");
    }

    // A marker that is not read counts as absent, so one slow command may not skip the next read.
    [Fact]
    public async Task OpenCircuit_WhileTheClientIsConnected_StillReadsAndLocks()
    {
        using var otherReplica = new RedisOutageHost();
        await otherReplica.Cache.SetAsync(SoftDeletedUserCache.KeyFor(1), true, TimeSpan.FromMinutes(20), Ct);
        using var host = new RedisOutageHost(sharesStoreWith: otherReplica);
        await host.OpenCircuitAsync(Ct);

        (await ReadMarkerAsync(host, 1)).Should().BeTrue();
        await using var handle = await TryLockAsync(host);

        handle.Should().NotBeNull();
    }

    [Fact]
    public async Task SharedRead_AfterAClientTimeout_IsAMissWithoutReachingRedis()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = new RedisTimeoutException(CommandFlags.None, "timed out", CommandStatus.WaitingToBeSent) };

        await ReadMarkerAsync(host, 1);
        await ReadMarkerAsync(host, 2);

        host.Store.Reads(Markers).Should().Be(1, "a command that timed out is a connection fault too");
    }

    [Fact]
    public async Task SharedRead_AfterTheWindow_ExactlyOneCallerProbes_AndASuccessClosesTheCircuit()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };
        await ReadMarkerAsync(host, 1);
        host.Fault = null;
        host.Time.Advance(TimeSpan.FromSeconds(10));
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Store.ReadGate = answer.Task;

        var concurrent = Enumerable.Range(2, 5).Select(user => ReadMarkerAsync(host, user)).ToArray();
        await Task.WhenAny(Task.WhenAll(concurrent.Skip(1)), Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Ct));

        host.Store.Reads(Markers).Should().Be(2, "the faulted read, then one probe while the others keep the miss");

        answer.SetResult();
        await Task.WhenAll(concurrent);
        await ReadMarkerAsync(host, 7);
        await ReadMarkerAsync(host, 8);
        host.Store.Reads(Markers).Should().Be(4, "the successful probe closed the circuit");
    }

    [Fact]
    public async Task SharedRead_WhenTheProbeFaults_StartsANewWindow()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };
        await ReadMarkerAsync(host, 1);
        host.Time.Advance(TimeSpan.FromSeconds(10));
        await ReadMarkerAsync(host, 2);
        host.Time.Advance(TimeSpan.FromSeconds(9));

        await ReadMarkerAsync(host, 3);

        host.Store.Reads(Markers).Should().Be(2, "the failed probe opened the circuit for another window");
    }

    [Fact]
    public async Task GetOrCreate_AfterAFault_RunsTheFactoryWithoutReachingRedis()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };
        await ReadMarkerAsync(host, 1);

        var value = await host.Cache.GetOrCreateAsync("report", _ => Task.FromResult("computed"), cancellationToken: Ct);

        value.Should().Be("computed");
        host.Store.Reads("report").Should().Be(0);
        host.Store.Writes("report").Should().Be(0);
    }

    [Fact]
    public async Task GenerationRead_AfterAFault_DoesNotReachRedis()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };
        await ReadMarkerAsync(host, 1);

        (await host.Cache.GetAsync<string>("catalog:1", Ct)).Should().BeNull();

        host.GenerationReads.Should().Be(0, "a boundary this process never saw answers with the baseline at once");
    }

    [Fact]
    public async Task FaultedGenerationRead_LetsTheEntryReadOfTheSameCallFailFast()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };

        (await host.Cache.GetAsync<string>("catalog:1", Ct)).Should().BeNull();

        host.GenerationReads.Should().BePositive();
        host.Store.Reads("catalog:1").Should().Be(0, "one cache call may wait out one fault, not one per command");
    }

    [Fact]
    public async Task LockAttempt_AfterAFault_FailsAtOnceWithTheConnectionException()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };
        await ReadMarkerAsync(host, 1);

        await FluentActions.Awaiting(() => TryLockAsync(host)).Should().ThrowAsync<RedisConnectionException>();

        host.LockAttempts.Should().Be(0);
    }

    [Fact]
    public async Task FaultedLockAttempt_OpensTheCircuitForReads()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };
        await FluentActions.Awaiting(() => TryLockAsync(host)).Should().ThrowAsync<RedisConnectionException>();

        await ReadMarkerAsync(host, 1);

        host.Store.Reads(Markers).Should().Be(0);
    }

    [Fact]
    public async Task FaultedCounter_OpensTheCircuitForReads()
    {
        using var host = new RedisOutageHost { Connected = false };
        await host.OpenCircuitAsync(Ct);

        await ReadMarkerAsync(host, 1);

        host.Store.Reads(Markers).Should().Be(0, "the counter store and the cache share the connection's circuit");
    }

    [Fact]
    public async Task FaultedRead_OpensTheCircuitForCounters()
    {
        using var host = new RedisOutageHost { Fault = RedisOutageHost.Down };
        await ReadMarkerAsync(host, 1);

        (await host.Counters.GetAsync("login:attempts:someone", Ct)).Should().Be(0);

        host.CounterReads.Should().Be(0);
    }

    // The server answered, so there is no timeout to save the next caller from.
    [Fact]
    public async Task ErrorReplyToARead_DoesNotOpenTheCircuit()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = ErrorReply };

        (await ReadMarkerAsync(host, 1)).Should().BeNull();
        await ReadMarkerAsync(host, 2);

        host.Store.Reads(Markers).Should().Be(2);
    }

    [Fact]
    public async Task ErrorReplyToALockAttempt_DoesNotOpenTheCircuit()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = ErrorReply };
        await FluentActions.Awaiting(() => TryLockAsync(host)).Should().ThrowAsync<RedisServerException>();

        await ReadMarkerAsync(host, 1);

        host.Store.Reads(Markers).Should().Be(1);
    }

    [Fact]
    public async Task ErrorReplyToTheProbe_ClosesTheCircuit()
    {
        using var host = new RedisOutageHost { Connected = false };
        await host.OpenCircuitAsync(Ct);
        host.Time.Advance(TimeSpan.FromSeconds(10));
        host.Fault = ErrorReply;
        await ReadMarkerAsync(host, 1);
        host.Fault = null;

        await ReadMarkerAsync(host, 2);

        host.Store.Reads(Markers).Should().Be(2, "an error reply is still an answer");
    }

    [Fact]
    public async Task BufferedStore_KeepsItsBufferInterface()
    {
        using var writer = new RedisOutageHost(buffered: true);
        using var reader = new RedisOutageHost(sharesStoreWith: writer, buffered: true);
        await writer.Cache.SetAsync("report", "value", TimeSpan.FromMinutes(5), Ct);

        (await reader.Cache.GetAsync<string>("report", Ct)).Should().Be("value");

        writer.Store.Writes("report").Should().Be(1);
        reader.Store.Reads("report").Should().Be(1);
        writer.Store.ArraysExchanged.Should().BeEmpty("the library exchanges buffers with a store that takes them");
        reader.Store.ArraysExchanged.Should().BeEmpty();
    }

    [Fact]
    public async Task BufferedStore_AfterAFault_ReadsAreMissesWithoutReachingRedis()
    {
        using var host = new RedisOutageHost(buffered: true) { Connected = false, Fault = RedisOutageHost.Down };

        (await ReadMarkerAsync(host, 1)).Should().BeNull();
        (await ReadMarkerAsync(host, 2)).Should().BeNull();

        host.Store.Reads(Markers).Should().Be(1);
    }

    // -- Controls --
    [Fact]
    public async Task CancelledRead_DoesNotOpenTheCircuit()
    {
        using var host = new RedisOutageHost { Connected = false };
        using var caller = new CancellationTokenSource();
        host.Store.ReadGate = new TaskCompletionSource().Task;
        var abandoned = host.Cache.GetFromSharedStoreAsync<bool?>(SoftDeletedUserCache.KeyFor(1), caller.Token);
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => abandoned).Should().ThrowAsync<OperationCanceledException>();
        host.Store.ReadGate = null;
        var before = host.Store.Reads(Markers);

        await ReadMarkerAsync(host, 2);

        host.Store.Reads(Markers).Should().Be(before + 1, "a caller that gave up says nothing about Redis");
    }

    // The cache library reads its own "everything was invalidated at" entry once, when the cache is
    // first used, and a failed read counts as "now": every entry older than that is then ignored for
    // the life of the process. Refusing that read on suspicion would disable the stored markers.
    [Fact]
    public async Task CacheFirstUsedWhileTheCircuitIsOpen_StillHonorsStoredMarkersAfterTheWindow()
    {
        using var otherReplica = new RedisOutageHost();
        await otherReplica.Cache.SetAsync(SoftDeletedUserCache.KeyFor(1), true, TimeSpan.FromMinutes(20), Ct);
        using var host = new RedisOutageHost(warm: false, sharesStoreWith: otherReplica);
        await host.OpenCircuitAsync(Ct);
        await ReadMarkerAsync(host, 2);

        host.Time.Advance(TimeSpan.FromSeconds(10));

        (await ReadMarkerAsync(host, 1)).Should().BeTrue();
    }

    [Fact]
    public async Task HealthyRedis_EveryReadAndLockAttemptReachesIt()
    {
        using var host = new RedisOutageHost();
        await host.Cache.SetAsync(SoftDeletedUserCache.KeyFor(1), true, TimeSpan.FromMinutes(1), Ct);

        (await ReadMarkerAsync(host, 1)).Should().BeTrue();
        (await ReadMarkerAsync(host, 1)).Should().BeTrue();
        await using var handle = await TryLockAsync(host);

        handle.Should().NotBeNull();
        host.Store.Reads(Markers).Should().Be(2);
        host.LockAttempts.Should().Be(1);
    }

    [Fact]
    public async Task WithoutARedisClient_AFaultingStoreIsStillReadEveryTime()
    {
        using var host = new RedisOutageHost(withMultiplexer: false) { Fault = new TimeoutException("another store") };

        await ReadMarkerAsync(host, 1);
        await ReadMarkerAsync(host, 2);

        host.Store.Reads(Markers).Should().Be(2, "the circuit belongs to a Redis connection, and this host has none");
    }

    private static Task<bool?> ReadMarkerAsync(RedisOutageHost host, int userId) =>
        host.Cache.GetFromSharedStoreAsync<bool?>(SoftDeletedUserCache.KeyFor(userId), Ct);

    private static Task<IAsyncDisposable?> TryLockAsync(RedisOutageHost host) =>
        host.Lock.TryAcquireAsync("redeem", TimeSpan.FromSeconds(30), TimeSpan.Zero, Ct);
}
