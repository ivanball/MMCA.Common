using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Messaging.Transports.PostgreSql;
using MMCA.Common.Infrastructure.Tests.Scheduling;

namespace MMCA.Common.Infrastructure.Tests.Messaging.Transports.PostgreSql;

/// <summary>
/// MOD-103: the PostgreSQL dead-letter retention sweep deletes the host queue's expired dead letters in
/// batches until a short batch, keeps them all when retention is off, and records the depth either way.
/// </summary>
public sealed class PostgreSqlDeadLetterCleanupServiceTests
{
    private static readonly TimeSpan Startup = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Cycle_DeletesExpiredDeadLettersInBatchesUntilAShortBatch()
    {
        var time = new FakeTimeProvider();
        var store = new FakePostgreSqlMessageStore();
        store.PurgeResults.Enqueue(PostgreSqlDeadLetterCleanupService.BatchSize);
        store.PurgeResults.Enqueue(PostgreSqlDeadLetterCleanupService.BatchSize);
        store.PurgeResults.Enqueue(7);
        using var sut = Sweep(store, time, retentionDays: 30);

        await sut.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(time, Startup, WaitForAsync(() => store.DeadLetterPurges.Count >= 3));
        await sut.StopAsync(CancellationToken.None);

        store.DeadLetterPurges.Should().HaveCount(3, "a full batch means more may be waiting; a short one ends the cycle");
        store.DeadLetterPurges.Should().AllSatisfy(purge =>
        {
            purge.Queue.Should().Be("demo-billing", "each consuming service sweeps only its own queue");
            purge.Retention.Should().Be(TimeSpan.FromDays(30));
            purge.Limit.Should().Be(PostgreSqlDeadLetterCleanupService.BatchSize);
        });
    }

    [Fact]
    public async Task Cycle_WithRetentionOff_KeepsEveryDeadLetter()
    {
        var time = new FakeTimeProvider();
        var store = new FakePostgreSqlMessageStore();
        var counted = 0;
        store.DeadLetterDepth = 42;
        using var sut = Sweep(store, time, retentionDays: 0, onCycle: () => Interlocked.Increment(ref counted));

        await sut.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(time, Startup, WaitForAsync(() => Volatile.Read(ref counted) > 0));
        await sut.StopAsync(CancellationToken.None);

        store.DeadLetterPurges.Should().BeEmpty("a retention of zero keeps dead letters forever");
    }

    [Fact]
    public void Settings_DefaultTheRetentionToThirtyDays_AndBindTheKey()
    {
        new PostgreSqlTransportSettings().DeadLetterRetentionDays.Should().Be(30);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MessageBus:PostgreSql:DeadLetterRetentionDays"] = "7" })
            .Build();

        PostgreSqlBrokerTransport.ReadSettings(configuration).DeadLetterRetentionDays.Should().Be(7);
    }

    private static PostgreSqlDeadLetterCleanupService Sweep(
        FakePostgreSqlMessageStore store,
        FakeTimeProvider time,
        int retentionDays,
        Action? onCycle = null) =>
        new(new CountingStore(store, onCycle), "demo-billing", retentionDays, cycleLock: null, time, NullLogger<PostgreSqlDeadLetterCleanupService>.Instance);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the sweep should have run");
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, CancellationToken.None);
        }
    }

    /// <summary>Signals each depth read (the end of a cycle) on top of the fake store.</summary>
    private sealed class CountingStore(FakePostgreSqlMessageStore inner, Action? onCycle) : IPostgreSqlMessageStore
    {
        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => inner.EnsureSchemaAsync(cancellationToken);

        public Task SubscribeAsync(string queue, IReadOnlyCollection<string> topics, CancellationToken cancellationToken) =>
            inner.SubscribeAsync(queue, topics, cancellationToken);

        public Task PublishAsync(Infrastructure.Messaging.Broker.OutgoingBrokerMessage message, CancellationToken cancellationToken) =>
            inner.PublishAsync(message, cancellationToken);

        public Task<IReadOnlyList<PostgreSqlClaimedMessage>> ClaimAsync(string queue, int limit, TimeSpan lease, CancellationToken cancellationToken) =>
            inner.ClaimAsync(queue, limit, lease, cancellationToken);

        public Task<bool> CompleteAsync(PostgreSqlClaimedMessage message, CancellationToken cancellationToken) =>
            inner.CompleteAsync(message, cancellationToken);

        public Task<bool> RedeliverAsync(PostgreSqlClaimedMessage message, TimeSpan delay, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken) =>
            inner.RedeliverAsync(message, delay, headers, cancellationToken);

        public Task<bool> DeadLetterAsync(PostgreSqlClaimedMessage message, string reason, string? detail, CancellationToken cancellationToken) =>
            inner.DeadLetterAsync(message, reason, detail, cancellationToken);

        public Task<bool> ReleaseAsync(PostgreSqlClaimedMessage message, CancellationToken cancellationToken) =>
            inner.ReleaseAsync(message, cancellationToken);

        public Task RenewAsync(IReadOnlyCollection<PostgreSqlClaimedMessage> messages, TimeSpan lease, CancellationToken cancellationToken) =>
            inner.RenewAsync(messages, lease, cancellationToken);

        public Task<TimeSpan?> NextDueAsync(string queue, CancellationToken cancellationToken) => inner.NextDueAsync(queue, cancellationToken);

        public Task<int> PurgeDeadLettersAsync(string queue, TimeSpan retention, int limit, CancellationToken cancellationToken) =>
            inner.PurgeDeadLettersAsync(queue, retention, limit, cancellationToken);

        public async Task<long> CountDeadLettersAsync(string queue, CancellationToken cancellationToken)
        {
            var depth = await inner.CountDeadLettersAsync(queue, cancellationToken);
            onCycle?.Invoke();
            return depth;
        }

        public Task ListenAsync(string queue, Action notified, CancellationToken cancellationToken) =>
            inner.ListenAsync(queue, notified, cancellationToken);
    }
}
