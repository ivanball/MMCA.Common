using AwesomeAssertions;
using MMCA.Common.Application.Auth;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Tests.Caching.RedisOutage;

/// <summary>
/// What the shared circuit may not do to a Redis that answers: hand out an entry another replica
/// invalidated, open on a failure that is not an outage, or stay open because a caller gave up.
/// </summary>
public sealed class RedisOutageRecoveryTests
{
    private const string Markers = "user:deleted:";

    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One cache call reads a token per boundary of its key. The first of them is the probe, so the
    // others are held back although Redis answers.
    [Fact]
    public async Task FirstReadAfterTheWindow_DoesNotServeAnEntryAnotherReplicaInvalidated()
    {
        using var writer = await InvalidatedEntryAsync();
        using var host = new RedisOutageHost(sharesStoreWith: writer);
        host.ReadsGenerationsOf(writer);
        await host.OpenCircuitAsync(Ct);
        host.Time.Advance(TimeSpan.FromSeconds(10));

        (await host.Cache.GetAsync<string>("catalog:1", Ct)).Should().BeNull("the prefix was invalidated and Redis answers");
    }

    // A token held back during the window is remembered as "never invalidated" for the local cache
    // duration, which is longer than the window.
    [Fact]
    public async Task ReadDuringTheWindow_DoesNotMakeLaterReadsServeAnInvalidatedEntry()
    {
        using var writer = await InvalidatedEntryAsync();
        using var host = new RedisOutageHost(sharesStoreWith: writer);
        host.ReadsGenerationsOf(writer);
        await host.OpenCircuitAsync(Ct);
        (await host.Cache.GetAsync<string>("catalog:1", Ct)).Should().BeNull("the circuit is open");
        host.Time.Advance(TimeSpan.FromSeconds(10));
        await ReadMarkerAsync(host, 1);

        (await host.Cache.GetAsync<string>("catalog:1", Ct)).Should().BeNull("the prefix was invalidated and the circuit is closed");
    }

    // Redis at its memory limit refuses increments and keeps answering reads.
    [Fact]
    public async Task ErrorReplyToACounter_DoesNotOpenTheCircuitForReads()
    {
        using var host = new RedisOutageHost
        {
            Connected = false,
            Fault = new RedisServerException(RedisErrorKind.OutOfMemory, CommandFlags.None, "OOM command not allowed when used memory > 'maxmemory'"),
        };
        await host.Counters.IncrementAsync("rl:someone", Ttl, Ct);
        host.Fault = null;

        await ReadMarkerAsync(host, 1);

        host.Store.Reads(Markers).Should().Be(1, "the server answered, so there is no timeout to save the next caller from");
    }

    // The library stores a value just under its size limit and then refuses to read it back, because
    // its own header puts the stored payload over the limit.
    [Fact]
    public async Task EntryOverTheReadLimit_DoesNotOpenTheCircuit()
    {
        using var writer = new RedisOutageHost(buffered: true);
        await writer.Cache.SetAsync("report", new string('a', 1024 * 1024), Ttl, Ct);
        using var host = new RedisOutageHost(sharesStoreWith: writer, buffered: true) { Connected = false };
        await host.Cache.GetAsync<string>("report", Ct);
        host.Store.Reads("report").Should().Be(1);

        await ReadMarkerAsync(host, 1);

        host.Store.Reads(Markers).Should().Be(1, "Redis answered; the library refused the size");
    }

    [Fact]
    public async Task ProbeOfACallerThatGaveUp_LeavesTheProbeToTheNextCaller()
    {
        using var host = new RedisOutageHost { Connected = false };
        await host.OpenCircuitAsync(Ct);
        host.Time.Advance(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        host.Store.ReadGate = new TaskCompletionSource().Task;
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => host.GuardedStore.GetAsync("abandoned", caller.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        host.Store.ReadGate = null;

        await ReadMarkerAsync(host, 1);

        host.Store.Reads(Markers).Should().Be(1, "nobody has asked Redis yet, so the next caller probes");
    }

    /// <summary>A replica that stored <c>catalog:1</c> and then invalidated its prefix.</summary>
    private static async Task<RedisOutageHost> InvalidatedEntryAsync()
    {
        var writer = new RedisOutageHost();
        await writer.Cache.SetAsync("catalog:1", "stale", Ttl, Ct);
        await writer.Cache.RemoveByPrefixAsync("catalog:", Ct);
        return writer;
    }

    private static Task<bool?> ReadMarkerAsync(RedisOutageHost host, int userId) =>
        host.Cache.GetFromSharedStoreAsync<bool?>(SoftDeletedUserCache.KeyFor(userId), Ct);
}
