using System.Net.WebSockets;
using AwesomeAssertions;
using Testcontainers.Redis;

namespace MMCA.Common.Infrastructure.Redis.Tests.LiveDelivery;

/// <summary>
/// Live delivery between two replicas of a multi-tenant service over one REAL Redis backplane, with clients
/// that hold access tokens the framework signed and validates. User ids repeat across tenants, so what is
/// proven is the address: a message replica A sends for acme's user 42 crosses Redis to acme's user 42 on
/// replica B and to nobody of globex, and the same for a broadcast.
/// <para>
/// The single-host twin (<c>LiveDeliveryTenantHostTests</c> in the API tier) uses a scripted authentication
/// scheme and no backplane, so it cannot say that the tenant claim survives a real token, or that the
/// tenant-qualified user and group names are the ones the backplane publishes and subscribes to.
/// </para>
/// </summary>
public sealed class LiveDeliveryBackplaneRedisTests : IAsyncLifetime
{
    private const int SharedUserId = 42;

    // How long a misrouted message is given to show up once every expected one has arrived: the backplane
    // delivers different channels independently, so arrival order alone proves nothing across them.
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);

    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();
    private readonly SigningKey _key = SigningKey.Create();

    private LiveDeliveryHost _replicaA = null!;
    private LiveDeliveryHost _replicaB = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _redis.StartAsync(Ct);
        _replicaA = await LiveDeliveryHost.StartAsync(_redis.GetConnectionString(), _key, Ct);
        _replicaB = await LiveDeliveryHost.StartAsync(_redis.GetConnectionString(), _key, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_replicaA is not null)
        {
            await _replicaA.DisposeAsync();
        }

        if (_replicaB is not null)
        {
            await _replicaB.DisposeAsync();
        }

        await _redis.DisposeAsync();
    }

    [Fact]
    public async Task SendToUser_FromReplicaA_ReachesThatTenantsUserOnReplicaB_AndNotTheOtherTenantsUser()
    {
        await using var acmeOnB = await _replicaB.ConnectAsync(_replicaA.SignIn("acme", SharedUserId), Ct);
        await using var globexOnB = await _replicaB.ConnectAsync(_replicaA.SignIn("globex", SharedUserId), Ct);
        await using var globexOnA = await _replicaA.ConnectAsync(_replicaA.SignIn("globex", SharedUserId), Ct);
        await using var otherAcmeUserOnB = await _replicaB.ConnectAsync(_replicaA.SignIn("acme", 7), Ct);

        await _replicaA.SendToUserAsync("acme", SharedUserId, "for-acme-42", Ct);
        await acmeOnB.WaitForAsync("for-acme-42", Ct);

        // Positive controls: the clients that must stay silent are connected and reachable from A.
        await _replicaA.SendToUserAsync("globex", SharedUserId, "for-globex-42", Ct);
        await _replicaA.SendToUserAsync("acme", 7, "for-acme-7", Ct);
        await globexOnB.WaitForAsync("for-globex-42", Ct);
        await globexOnA.WaitForAsync("for-globex-42", Ct);
        await otherAcmeUserOnB.WaitForAsync("for-acme-7", Ct);
        await Task.Delay(SettleTime, Ct);

        acmeOnB.Received.Should().Equal("for-acme-42");
        globexOnB.Received.Should().Equal(["for-globex-42"], "globex's user 42 is a different person from acme's user 42");
        globexOnA.Received.Should().Equal(["for-globex-42"], "the sending replica's own connections are addressed by tenant too");
        otherAcmeUserOnB.Received.Should().Equal("for-acme-7");
    }

    [Fact]
    public async Task Broadcast_FromReplicaA_ReachesEveryUserOfThatTenantOnBothReplicas_AndNoOtherTenant()
    {
        await using var acmeOnA = await _replicaA.ConnectAsync(_replicaA.SignIn("acme", SharedUserId), Ct);
        await using var acmeOnB = await _replicaB.ConnectAsync(_replicaA.SignIn("acme", 7), Ct);
        await using var globexOnB = await _replicaB.ConnectAsync(_replicaA.SignIn("globex", SharedUserId), Ct);

        await _replicaA.BroadcastAsync("acme", "acme-news", Ct);
        await acmeOnA.WaitForAsync("acme-news", Ct);
        await acmeOnB.WaitForAsync("acme-news", Ct);

        // Positive control for globex, over the same broadcast path.
        await _replicaA.BroadcastAsync("globex", "globex-news", Ct);
        await globexOnB.WaitForAsync("globex-news", Ct);
        await Task.Delay(SettleTime, Ct);

        acmeOnA.Received.Should().Equal("acme-news");
        acmeOnB.Received.Should().Equal("acme-news");
        globexOnB.Received.Should().Equal(["globex-news"], "a broadcast stays in the tenant it was sent from");
    }

    // What makes the two proofs above about real tokens: the replicas check the signature. The refusal is a
    // 4xx to the upgrade request; which one depends on the gate that answers first (with a tenant required,
    // the tenant gate does, because a principal nobody authenticated has no tenant claim).
    [Fact]
    public async Task AConnection_WithATokenSignedByAnotherKey_IsRefused()
    {
        await using var impostor = await LiveDeliveryHost.StartAsync(_redis.GetConnectionString(), SigningKey.Create(), Ct);

        var act = () => _replicaB.ConnectAsync(impostor.SignIn("acme", SharedUserId), Ct);

        (await act.Should().ThrowAsync<WebSocketException>()).WithMessage("*status code '4*");
    }
}
