using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Messaging;

/// <summary>
/// <see cref="IEventBus"/> implementation for microservice (broker) deployments. Persists
/// integration events to the outbox and signals the <see cref="OutboxProcessor"/> to drain
/// them, but does NOT dispatch in-process. The <c>OutboxProcessor</c> picks up the entries
/// and publishes via <see cref="MMCA.Common.Application.Messaging.IMessageBus"/>, which in
/// broker mode is wired to <see cref="BrokerMessageBus"/>, which publishes through the selected broker transport.
/// <para>
/// Replaces <see cref="InProcessEventBus"/> when <c>AddBrokerMessaging</c> is called.
/// The two implementations differ in whether they dispatch in-process:
/// <list type="bullet">
///   <item><see cref="InProcessEventBus"/>: dispatch in-process (with the outbox enabled: write outbox, dispatch in-process, mark processed).</item>
///   <item><see cref="BrokerEventBus"/>: write outbox → signal processor → return.</item>
/// </list>
/// In broker mode the in-process dispatch would be incorrect because consumers live in
/// other processes; the OutboxProcessor's broker-publish path is the only correct delivery
/// channel.
/// </para>
/// </summary>
public sealed class BrokerEventBus(
    IDbContextFactory dbContextFactory,
    IOutboxSignal outboxSignal,
    FrameworkTableTargets tableTargets,
    IOptions<OutboxSettings> outboxOptions) : IEventBus
{
    /// <inheritdoc />
    public Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        return PublishBatchAsync([integrationEvent], owner: null, cancellationToken);
    }

    /// <inheritdoc />
    public Task PublishAsync(IEnumerable<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(integrationEvents);

        var events = integrationEvents as IIntegrationEvent[] ?? [.. integrationEvents];
        if (events.Length == 0)
            return Task.CompletedTask;

        return PublishBatchAsync(events, owner: null, cancellationToken);
    }

    /// <inheritdoc />
    public Task PublishForAsync<TOwner>(IIntegrationEvent integrationEvent, CancellationToken cancellationToken)
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        return PublishBatchAsync([integrationEvent], typeof(TOwner), cancellationToken);
    }

    /// <inheritdoc />
    public Task PublishForAsync<TOwner>(IEnumerable<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken)
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(integrationEvents);

        var events = integrationEvents as IIntegrationEvent[] ?? [.. integrationEvents];
        if (events.Length == 0)
            return Task.CompletedTask;

        return PublishBatchAsync(events, typeof(TOwner), cancellationToken);
    }

    /// <summary>
    /// Persists every event of the batch to the outbox in ONE save, then wakes the processor once.
    /// A save per event would cost a round trip per event and would not be atomic: a failure partway
    /// through a batch would leave the earlier events committed and the rest unwritten, so a caller
    /// that saw a failure could not tell what had already been published.
    /// One save makes the batch all-or-nothing, and one signal is all the processor can consume
    /// anyway (<see cref="IOutboxSignal"/> caps at a single permit and discards the surplus).
    /// </summary>
    private async Task PublishBatchAsync(IIntegrationEvent[] events, Type? owner, CancellationToken cancellationToken)
    {
        // With an owner the rows go to the database that owns it, so they commit with the caller's
        // change; with none, to the one configured outbox source, as before.
        var target = owner is null
            ? tableTargets.Home(outboxOptions.Value.DataSource, outboxOptions.Value.DatabaseName)
            : tableTargets.OwnedBy(owner, nameof(BrokerEventBus));
        var context = dbContextFactory.GetDbContext(target);

        if (!context.Engine.Capabilities.IsRelational && owner is not null)
        {
            throw new InvalidOperationException(
                $"BrokerEventBus requires an outbox-enabled data source. The data source '{target}' that owns '{owner.FullName}' does not support OutboxMessage. Name an owner stored in SQL Server, PostgreSQL or SQLite, or publish without an owner.");
        }

        if (!context.Engine.Capabilities.IsRelational)
        {
            // No outbox support (e.g., Cosmos DB) — broker mode is incompatible with this
            // datasource. Throwing here surfaces the misconfiguration loudly rather than
            // silently dropping events.
            throw new InvalidOperationException(
                $"BrokerEventBus requires an outbox-enabled data source. The configured outbox target '{target}' (Outbox:DataSource='{outboxOptions.Value.DataSource}', Outbox:DatabaseName='{outboxOptions.Value.DatabaseName}') does not support OutboxMessage. Configure SQL Server, PostgreSQL or SQLite, or fall back to InProcessEventBus.");
        }

        // One read of the scope's ambient context for the whole batch, through the live accessor the
        // scoped context factory attached: the batch is one caller's work, so one origin describes it.
        var origin = context.CurrentOutboxOrigin;

        var outboxEntries = new List<OutboxMessage>(events.Length);
        foreach (var integrationEvent in events)
            outboxEntries.Add(OutboxMessage.FromDomainEvent(integrationEvent, origin));

        // EF DbSet.AddRange is intentionally synchronous (in-memory); AddRangeAsync is only for special value generators (EF guidance).
        context.Set<OutboxMessage>().AddRange(outboxEntries);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Wake the OutboxProcessor immediately so the broker publish doesn't wait for the
        // next polling cycle. The processor batches and publishes via IMessageBus. Inside an open
        // transaction the rows are not visible to the processor until the commit, so the wake is
        // owed to the same post-commit hook the save interceptor uses (dropped on rollback) instead
        // of being spent on a query that cannot see them.
        if (context.Database.CurrentTransaction is not null)
        {
            DomainEventSaveChangesInterceptor.DeferUntilCommit(context, _ =>
            {
                outboxSignal.Signal();
                return Task.CompletedTask;
            });
            return;
        }

        outboxSignal.Signal();
    }
}
