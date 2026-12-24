using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Messaging;

/// <summary>
/// In-process event bus that dispatches integration events via <see cref="IDomainEventDispatcher"/>.
/// This is the default implementation: all modules run in the same process, so events are
/// dispatched synchronously, or, when the call runs inside an open transaction (an
/// <c>ITransactional</c> command), right after that transaction commits and never if it rolls back.
/// When the outbox is enabled (<c>MessageBus:EnableOutbox=true</c>; it
/// resolves to off by default for the in-process provider) the events are persisted to the outbox
/// first, under a lease, and the <see cref="OutboxProcessor"/> provides at-least-once retry for events
/// that fail during in-process dispatch; with it off they are dispatched directly, with no retry.
/// <para>
/// A batch is dispatched one event at a time through the same per-event loop the save interceptor
/// uses (<see cref="InProcessDispatch"/>), so one failing event settles only itself (and the later
/// events sharing its ordering key) instead of the whole batch. A handler failure does NOT surface to
/// the caller, exactly as it does not surface from the save that raised a local event: with the outbox
/// on, the rows are committed before dispatch, so the failed event is still delivered by the
/// processor and an exception would report a failure for work that is going to happen; with it off,
/// nothing could retry the event either way, so the failure is logged at Error and the next event
/// runs. A failure to persist the rows (the save itself) still throws, because then nothing was
/// published.
/// </para>
/// <para>
/// A broker deployment does not register a replacement by hand: a non-in-process
/// <c>MessageBus:Provider</c> makes <c>AddBrokerMessaging</c> replace this registration with
/// <c>BrokerEventBus</c>, which only writes the outbox rows for the processor to publish.
/// </para>
/// </summary>
/// <param name="dbContextFactory">Scoped factory resolving the outbox target's context.</param>
/// <param name="domainEventDispatcher">Dispatches the published events in-process.</param>
/// <param name="tableTargets">Names the database a batch is written to: the configured outbox
/// publish target, or the database of the entity an owner-routed publish names.</param>
/// <param name="outboxOptions">Configurable outbox settings supplying that target.</param>
/// <param name="timeProvider">Clock stamping <c>ProcessedOn</c> on the dispatched rows; resolved from
/// the container <c>AddServices</c> registers it in.</param>
/// <param name="logger">Logs each event whose in-process dispatch failed.</param>
/// <param name="messageBusOptions">Transport posture supplying <c>IsOutboxEnabled</c>. A host that
/// resolves no options (and any test constructing this type directly) keeps the outbox path, so the
/// opt-out is only ever taken because configuration asked for it.</param>
public sealed partial class InProcessEventBus(
    IDbContextFactory dbContextFactory,
    IDomainEventDispatcher domainEventDispatcher,
    FrameworkTableTargets tableTargets,
    IOptions<OutboxSettings> outboxOptions,
    TimeProvider timeProvider,
    ILogger<InProcessEventBus> logger,
    IOptions<MessageBusSettings>? messageBusOptions = null) : IEventBus
{
    private readonly TimeProvider _timeProvider = timeProvider;

    private readonly bool _outboxEnabled = messageBusOptions?.Value.IsOutboxEnabled ?? true;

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
    /// Persists all events to the outbox in a single save, under a lease so no replica's processor
    /// delivers them while this call is still dispatching them, then dispatches each one in-process and
    /// settles the rows on each event's outcome: delivered rows are marked processed with one set-based
    /// update, the rest have their lease released so the processor's next poll retries them
    /// (at-least-once delivery; handlers are idempotent via the inbox store). Unlike the save
    /// interceptor the bus does not wake the processor for them: retrying a failed handler is not
    /// latency-critical, and the poll interval bounds the wait.
    /// <para>
    /// With the outbox turned off (<c>MessageBus:EnableOutbox</c> resolving to false: set to false, or
    /// left unset, which is the in-process default) the direct-dispatch branch below is taken
    /// instead: no rows, no save, no processor to retry. That is the same path a context without
    /// outbox support already takes.
    /// </para>
    /// <para>
    /// When the outbox target's context has an open transaction, both branches defer the dispatch
    /// until that transaction commits (the outbox branch still writes its rows now, inside the
    /// transaction), exactly as the save interceptor defers a transactional save's events: handlers
    /// only ever see committed state, and a rollback runs none of them.
    /// </para>
    /// </summary>
    private async Task PublishBatchAsync(IIntegrationEvent[] events, Type? owner, CancellationToken cancellationToken)
    {
        // With an owner everything below runs against the database that owns it (the rows, the
        // open-transaction check, the deferral), so the event commits with the caller's change; with
        // none, against the one configured outbox source, as before. An owner nothing registers
        // throws here whether or not the outbox is on: it is a programming error either way.
        var target = owner is null
            ? tableTargets.Home(outboxOptions.Value.DataSource, outboxOptions.Value.DatabaseName)
            : tableTargets.OwnedBy(owner, nameof(InProcessEventBus));
        var context = dbContextFactory.GetDbContext(target);

        // Inside an open transaction (an ITransactional command) the handlers must not run yet: a
        // rollback would leave their side effects behind for state that never committed, and a
        // handler that opens its own scope could not even see the uncommitted rows. The dispatch is
        // queued on the same post-commit hook the save interceptor uses, so the factory runs it after
        // a successful commit and drops it on rollback, on both branches below.
        var deferToCommit = context.Database.CurrentTransaction is not null;

        // One read of the scope's ambient context for the whole batch, through the live accessor the
        // scoped context factory attached: the batch is one caller's work, so one origin describes it,
        // on its rows and for the scopes its handlers open.
        var origin = context.CurrentOutboxOrigin;

        if (!context.Engine.Capabilities.IsRelational || !_outboxEnabled)
        {
            if (deferToCommit)
            {
                DomainEventSaveChangesInterceptor.DeferUntilCommit(
                    context, ct => InProcessDispatch.DispatchUnbackedAsync(domainEventDispatcher, logger, events, origin, ct));
                return;
            }

            await InProcessDispatch.DispatchUnbackedAsync(domainEventDispatcher, logger, events, origin, cancellationToken).ConfigureAwait(false);
            return;
        }

        var leaseToken = Guid.NewGuid();
        var leasedUntil = _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(outboxOptions.Value.LeaseSeconds);

        var outboxEntries = new List<OutboxMessage>(events.Length);
        foreach (var integrationEvent in events)
        {
            var entry = OutboxMessage.FromDomainEvent(integrationEvent, origin);
            entry.LockedUntil = leasedUntil;
            entry.LockToken = leaseToken;
            outboxEntries.Add(entry);
        }

        // EF DbSet.AddRange is intentionally synchronous (in-memory); AddRangeAsync is only for special value generators (EF guidance).
        context.Set<OutboxMessage>().AddRange(outboxEntries);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (deferToCommit)
        {
            // The rows are written inside the transaction and commit (or roll back) with the caller's
            // change; their lease keeps every processor off them until this deferred dispatch settles
            // them, or until it expires if the flush never runs.
            DomainEventSaveChangesInterceptor.DeferUntilCommit(
                context, ct => DispatchAndSettleAsync(context, events, outboxEntries, origin, leaseToken, ct));
            return;
        }

        await DispatchAndSettleAsync(context, events, outboxEntries, origin, leaseToken, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatches the committed batch one event at a time and settles each row on its event's outcome,
    /// exactly as the save interceptor settles a save's local events. A cancellation or a failed
    /// finalize records no outcome, so every row of the batch goes back to the processor (a row
    /// already stamped processed is unaffected by the release, and its handlers do not run again).
    /// </summary>
    private async Task DispatchAndSettleAsync(
        ApplicationDbContext context,
        IIntegrationEvent[] events,
        List<OutboxMessage> outboxEntries,
        OutboxOrigin origin,
        Guid leaseToken,
        CancellationToken cancellationToken)
    {
        try
        {
            var (delivered, undelivered) = await InProcessDispatch.DispatchBackedAsync(
                domainEventDispatcher, logger, events, outboxEntries, origin, cancellationToken).ConfigureAwait(false);

            await OutboxFinalizer.MarkProcessedAsync(context, delivered, _timeProvider, cancellationToken).ConfigureAwait(false);

            if (undelivered.Count == 0)
                return;

            await InProcessDispatch.ReleaseLeaseAsync(context, undelivered, leaseToken, logger).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The rows are committed: the processor delivers them, so the publish must not report a failure
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogDispatchError(logger, ex);
            await InProcessDispatch.ReleaseLeaseAsync(context, outboxEntries, leaseToken, logger).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "In-process dispatch of a published batch did not complete; the outbox processor will deliver its remaining events")]
    private static partial void LogDispatchError(ILogger logger, Exception exception);
}
