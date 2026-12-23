using AwesomeAssertions;
using MMCA.Common.Application.Auth;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Tests.Caching.RedisOutage;

/// <summary>
/// Writes, removals and prefix invalidations are skipped only while the circuit is open AND the
/// client reports it is not connected. A command issued just after recovery must reach Redis even
/// though the circuit is still open.
/// </summary>
public sealed class RedisOutageWriteTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Write_CircuitOpenAndDisconnected_IsNotSent()
    {
        using var host = await OpenAndDisconnectedAsync();

        await IgnoringRedisFaultAsync(() => host.Cache.SetAsync("report", "value", Ttl, Ct));

        host.Store.Writes("report").Should().Be(0);
    }

    [Fact]
    public async Task Removal_CircuitOpenAndDisconnected_FailsAtOnceWithTheConnectionException()
    {
        using var host = await OpenAndDisconnectedAsync();

        await FluentActions.Awaiting(() => host.Cache.RemoveAsync("report", Ct))
            .Should().ThrowAsync<RedisConnectionException>("the caller must learn that the record was not removed");

        host.Store.Removals("report").Should().Be(0);
    }

    [Fact]
    public async Task Invalidation_CircuitOpenAndDisconnected_FailsAtOnceAndStillAppliesInThisProcess()
    {
        using var host = new RedisOutageHost();
        await host.Cache.SetAsync("catalog:1", "stale", Ttl, Ct);
        (await host.Cache.GetAsync<string>("catalog:1", Ct)).Should().Be("stale");
        await host.OpenCircuitAsync(Ct);
        host.Connected = false;

        await FluentActions.Awaiting(() => host.Cache.RemoveByPrefixAsync("catalog:", Ct))
            .Should().ThrowAsync<RedisConnectionException>();

        host.GenerationWrites.Should().Be(0);
        (await host.Cache.GetAsync<string>("catalog:1", Ct)).Should().BeNull("this process adopted the new token before the skipped write");
    }

    [Fact]
    public async Task FaultedWrite_OpensTheCircuitForReads()
    {
        using var host = new RedisOutageHost { Connected = false, Fault = RedisOutageHost.Down };
        await IgnoringRedisFaultAsync(() => host.Cache.SetAsync(SoftDeletedUserCache.KeyFor(1), true, Ttl, Ct));

        await host.Cache.GetFromSharedStoreAsync<bool?>(SoftDeletedUserCache.KeyFor(2), Ct);

        host.Store.Reads("user:deleted:2").Should().Be(0);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task CounterReset_CircuitOpen_IsSentOnlyWhileConnected(bool connected, int sent)
    {
        using var host = new RedisOutageHost();
        await host.OpenCircuitAsync(Ct);
        host.Connected = connected;

        await host.Counters.ResetAsync("login:attempts:someone", Ct);

        host.CounterResets.Should().Be(sent, "a skipped reset would leave a signed-in user near the lockout");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task BufferedStore_Write_CircuitOpen_IsSentOnlyWhileConnected(bool connected, int sent)
    {
        using var host = new RedisOutageHost(buffered: true);
        await host.OpenCircuitAsync(Ct);
        host.Connected = connected;

        await IgnoringRedisFaultAsync(() => host.Cache.SetAsync("report", "value", Ttl, Ct));

        host.Store.Writes("report").Should().Be(sent);
    }

    // -- Controls: the circuit is open, the client is connected again --
    [Fact]
    public async Task Write_CircuitOpenButConnected_IsSent()
    {
        using var host = new RedisOutageHost();
        await host.OpenCircuitAsync(Ct);

        await host.Cache.SetAsync(SoftDeletedUserCache.KeyFor(1), true, Ttl, Ct);

        host.Store.Writes("user:deleted:1").Should().Be(1);
    }

    [Fact]
    public async Task Removal_CircuitOpenButConnected_IsSent()
    {
        using var host = new RedisOutageHost();
        await host.OpenCircuitAsync(Ct);

        await host.Cache.RemoveAsync("oauth:code", Ct);

        host.Store.Removals("oauth:code").Should().Be(1, "a skipped removal would leave a single-use record usable");
    }

    [Fact]
    public async Task Invalidation_CircuitOpenButConnected_IsSent()
    {
        using var host = new RedisOutageHost();
        await host.OpenCircuitAsync(Ct);

        await host.Cache.RemoveByPrefixAsync("catalog:", Ct);

        host.GenerationWrites.Should().Be(1);
    }

    // The marker is written and then read back from the shared store; a read-back refused by the
    // still open circuit would report a marker that did reach Redis as missing.
    [Fact]
    public async Task DeletedUserMarker_JustAfterRecovery_IsStoredAndConfirmed()
    {
        using var host = new RedisOutageHost();
        await host.OpenCircuitAsync(Ct);

        await FluentActions.Awaiting(() => SoftDeletedUserCache.MarkDeletedForAsync(host.Cache, 1, Ttl, Ct))
            .Should().NotThrowAsync();

        host.Store.Writes("user:deleted:1").Should().Be(1);
    }

    [Fact]
    public async Task Write_DisconnectedAfterTheWindow_IsSent()
    {
        using var host = await OpenAndDisconnectedAsync();
        host.Time.Advance(TimeSpan.FromSeconds(10));

        await host.Cache.SetAsync("report", "value", Ttl, Ct);

        host.Store.Writes("report").Should().Be(1, "both conditions are needed to skip a write");
    }

    private static async Task<RedisOutageHost> OpenAndDisconnectedAsync()
    {
        var host = new RedisOutageHost();
        await host.OpenCircuitAsync(Ct);
        host.Connected = false;
        return host;
    }

    /// <summary>Whether a skipped write surfaces is the cache library's choice, so either is accepted.</summary>
    private static async Task IgnoringRedisFaultAsync(Func<Task> write)
    {
        try
        {
            await write();
        }
        catch (RedisConnectionException)
        {
            // Accepted: the assertion that follows is about what was sent.
        }
    }
}
