using System.Collections.Concurrent;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Transports.PostgreSql;

namespace MMCA.Common.Infrastructure.Tests.Messaging.Transports.PostgreSql;

/// <summary>
/// An in-memory <see cref="IPostgreSqlMessageStore"/>: rows waiting to be claimed, and a record of every
/// settle. Claims hand each pending row out once.
/// </summary>
internal sealed class FakePostgreSqlMessageStore : IPostgreSqlMessageStore
{
    private readonly ConcurrentQueue<PostgreSqlClaimedMessage> _pending = new();
    private long _nextId;

    private int _schemaCalls;

    public int SchemaCalls => Volatile.Read(ref _schemaCalls);

    /// <summary>Gets how many rows no receiver has claimed yet.</summary>
    public int PendingCount => _pending.Count;

    public ConcurrentQueue<(string Queue, string[] Topics)> Subscriptions { get; } = new();

    public ConcurrentQueue<OutgoingBrokerMessage> Published { get; } = new();

    public ConcurrentQueue<PostgreSqlClaimedMessage> Completed { get; } = new();

    public ConcurrentQueue<(PostgreSqlClaimedMessage Message, TimeSpan Delay, IReadOnlyDictionary<string, string> Headers)> Redelivered { get; } = new();

    public ConcurrentQueue<(PostgreSqlClaimedMessage Message, string Reason, string? Detail)> DeadLettered { get; } = new();

    public ConcurrentQueue<PostgreSqlClaimedMessage> Released { get; } = new();

    public ConcurrentQueue<(long[] Ids, TimeSpan Lease)> Renewed { get; } = new();

    public bool SettleResult { get; set; } = true;

    public bool ThrowOnRedeliver { get; set; }

    public ConcurrentQueue<(string Queue, TimeSpan Retention, int Limit)> DeadLetterPurges { get; } = new();

    /// <summary>The rows each successive purge call reports deleted; 0 once exhausted.</summary>
    public Queue<int> PurgeResults { get; } = new();

    public long DeadLetterDepth { get; set; }

    public PostgreSqlClaimedMessage Enqueue(string eventName = "order-placed", int deliveryCount = 1, int? redeliveryCount = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { [BrokerHeaders.EventName] = eventName };
        if (redeliveryCount is { } redeliveries)
        {
            headers[BrokerHeaders.RedeliveryCount] = redeliveries.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var message = new PostgreSqlClaimedMessage(
            Interlocked.Increment(ref _nextId),
            Guid.NewGuid(),
            Guid.NewGuid(),
            headers,
            [1, 2],
            deliveryCount);
        _pending.Enqueue(message);
        return message;
    }

    public Task<int> PurgeDeadLettersAsync(string queue, TimeSpan retention, int limit, CancellationToken cancellationToken)
    {
        DeadLetterPurges.Enqueue((queue, retention, limit));
        lock (PurgeResults)
        {
            return Task.FromResult(PurgeResults.Count > 0 ? PurgeResults.Dequeue() : 0);
        }
    }

    public Task<long> CountDeadLettersAsync(string queue, CancellationToken cancellationToken) =>
        Task.FromResult(DeadLetterDepth);

    public Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _schemaCalls);
        return Task.CompletedTask;
    }

    public Task SubscribeAsync(string queue, IReadOnlyCollection<string> topics, CancellationToken cancellationToken)
    {
        Subscriptions.Enqueue((queue, topics.ToArray()));
        return Task.CompletedTask;
    }

    public Task PublishAsync(OutgoingBrokerMessage message, CancellationToken cancellationToken)
    {
        Published.Enqueue(message);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PostgreSqlClaimedMessage>> ClaimAsync(string queue, int limit, TimeSpan lease, CancellationToken cancellationToken)
    {
        List<PostgreSqlClaimedMessage> claimed = [];
        while (claimed.Count < limit && _pending.TryDequeue(out var message))
        {
            claimed.Add(message);
        }

        return Task.FromResult<IReadOnlyList<PostgreSqlClaimedMessage>>(claimed);
    }

    public Task<bool> CompleteAsync(PostgreSqlClaimedMessage message, CancellationToken cancellationToken)
    {
        Completed.Enqueue(message);
        return Task.FromResult(SettleResult);
    }

    public Task<bool> RedeliverAsync(PostgreSqlClaimedMessage message, TimeSpan delay, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        if (ThrowOnRedeliver)
        {
            throw new InvalidOperationException("redeliver failed");
        }

        Redelivered.Enqueue((message, delay, headers));
        return Task.FromResult(SettleResult);
    }

    public Task<bool> DeadLetterAsync(PostgreSqlClaimedMessage message, string reason, string? detail, CancellationToken cancellationToken)
    {
        DeadLettered.Enqueue((message, reason, detail));
        return Task.FromResult(SettleResult);
    }

    public Task<bool> ReleaseAsync(PostgreSqlClaimedMessage message, CancellationToken cancellationToken)
    {
        Released.Enqueue(message);
        return Task.FromResult(true);
    }

    public Task RenewAsync(IReadOnlyCollection<PostgreSqlClaimedMessage> messages, TimeSpan lease, CancellationToken cancellationToken)
    {
        Renewed.Enqueue(([.. messages.Select(m => m.Id)], lease));
        return Task.CompletedTask;
    }

    public Task<TimeSpan?> NextDueAsync(string queue, CancellationToken cancellationToken) =>
        Task.FromResult<TimeSpan?>(_pending.IsEmpty ? null : TimeSpan.Zero);

    public async Task ListenAsync(string queue, Action notified, CancellationToken cancellationToken)
    {
        notified();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
