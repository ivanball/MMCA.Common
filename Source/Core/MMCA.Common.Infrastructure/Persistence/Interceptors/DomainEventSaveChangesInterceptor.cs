using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Services.Events;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

namespace MMCA.Common.Infrastructure.Persistence.Interceptors;

/// <summary>
/// EF Core interceptor that captures domain events from aggregate roots before persistence,
/// serializes them to the outbox table atomically, and routes them after successful persistence:
/// <list type="bullet">
///   <item><b>Local domain events</b> are dispatched in-process via
///   <see cref="IDomainEventDispatcher"/> and their outbox rows marked processed; the
///   <see cref="OutboxProcessor"/> acts as a safety net if that dispatch fails. On the async path
///   their rows are inserted already leased (<c>Outbox:LeaseSeconds</c>), so no replica's poller
///   delivers an event a second time while this process is still handling it; a failed dispatch
///   releases the lease so the processor retries promptly, and a crash leaves the rows to be
///   retried once the lease expires. A local event with no handler registered in this host for its
///   exact type (<see cref="DomainEventDispatcher.HasDomainEventHandlers"/>) gets neither a row nor a
///   dispatch, since delivering it would reach nothing.</item>
///   <item><b>Integration events</b> (<see cref="IIntegrationEvent"/>) are NOT dispatched
///   in-process: their outbox rows stay unprocessed and the <see cref="OutboxProcessor"/>
///   publishes them via <c>IMessageBus</c>, so the registered transport (in-process for the
///   monolith, broker for extracted services) determines delivery. This makes
///   <c>AddDomainEvent(integrationEvent)</c> broker-correct: dispatching such events locally
///   and marking them processed would mean they silently never reach the wire.</item>
/// </list>
/// <para>
/// When the save runs inside an active transaction (the Transactional decorator path), all
/// post-save work is <b>deferred until after commit</b>: <see cref="MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.DbContextFactory"/>
/// (and <see cref="ApplicationDbContext"/> on its own key-fix-up transaction) calls
/// <see cref="FlushDeferredAsync"/> after a successful commit and <see cref="DropDeferred"/> on
/// rollback. This keeps handler side effects (email, cache
/// writes, pushes) from acting on state that never commits, and keeps execution-strategy
/// retries from dispatching the same events once per attempt.
/// </para>
/// </summary>
/// <param name="domainEventDispatcher">Dispatches domain events to in-process handlers.</param>
/// <param name="logger">Logger for error diagnostics.</param>
/// <param name="outboxSignal">Signal to wake the outbox processor for pending rows.</param>
/// <param name="timeProvider">Clock stamping <c>ProcessedOn</c> on locally dispatched outbox rows;
/// resolved from the container <c>AddInfrastructure</c> registers it in, so tests can drive the stamp
/// deterministically.</param>
/// <param name="messageBusOptions">Transport posture supplying <c>IsOutboxEnabled</c>. When the
/// outbox is off (<c>MessageBus:EnableOutbox</c> resolving to false: set to false, or left unset,
/// which is the in-process default) no rows are written
/// and every captured event is dispatched in-process, exactly as a context without outbox support
/// already behaves. With the outbox off a handler failure is logged at Error and nothing retries
/// it (each event dispatches on its own, so one failure does not stop the next); handlers that
/// need retry need the outbox. A host that resolves no options keeps the outbox path.</param>
/// <param name="outboxOptions">Supplies <c>Outbox:LeaseSeconds</c>, the lease a local event's row is
/// inserted under while its in-process dispatch runs. A host that resolves no options gets the
/// setting's default.</param>
public sealed partial class DomainEventSaveChangesInterceptor(
    IDomainEventDispatcher domainEventDispatcher,
    ILogger<DomainEventSaveChangesInterceptor> logger,
    Outbox.Processing.IOutboxSignal outboxSignal,
    TimeProvider timeProvider,
    Microsoft.Extensions.Options.IOptions<Messaging.MessageBusSettings>? messageBusOptions = null,
    Microsoft.Extensions.Options.IOptions<Outbox.Administration.OutboxSettings>? outboxOptions = null) : SaveChangesInterceptor
{
    private readonly TimeProvider _timeProvider = timeProvider;

    private readonly bool _outboxEnabled = messageBusOptions?.Value.IsOutboxEnabled ?? true;

    private readonly int _localLeaseSeconds = (outboxOptions?.Value ?? new Outbox.Administration.OutboxSettings()).LeaseSeconds;

    /// <summary>
    /// Per-context state captured before save and consumed after save.
    /// Uses <see cref="ConditionalWeakTable{TKey,TValue}"/> so state is automatically
    /// cleaned up when the context is disposed, without leaking memory.
    /// </summary>
    private static readonly ConditionalWeakTable<DbContext, CapturedState> StateTable = [];

    /// <summary>
    /// Post-save work deferred until the surrounding transaction commits, keyed by context, run in
    /// the order it was deferred. Each entry closes over whatever owns it (this interceptor's captured
    /// state, a batch <c>InProcessEventBus</c> published, or the outbox wake-up <c>BrokerEventBus</c>
    /// owes), so the factory can flush through a static entry point without a DI edge back to any of
    /// those types.
    /// </summary>
    private static readonly ConditionalWeakTable<DbContext, List<Func<CancellationToken, Task>>> DeferredTable = [];

    /// <summary>
    /// Aggregate instances whose events must not be captured on the current save, keyed by context.
    /// Registered by <see cref="MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.DbContextFactory"/>
    /// while it splits a save into per-table IDENTITY_INSERT rounds, and cleared again once the
    /// round completes.
    /// </summary>
    private static readonly ConditionalWeakTable<DbContext, HashSet<object>> CaptureExclusionTable = [];

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        // Only the async path dispatches in-process, so only it leases the local rows it writes.
        if (eventData.Context is ApplicationDbContext context)
            CaptureEventsAndPersistToOutbox(context, _outboxEnabled, NewLocalLease());

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        // No lease: the sync path never dispatches in-process (see SavedChanges), so its rows belong
        // to the processor from the start and must not wait out a lease nobody will release.
        if (eventData.Context is ApplicationDbContext context)
            CaptureEventsAndPersistToOutbox(context, _outboxEnabled, localLease: null);

        return base.SavingChanges(eventData, result);
    }

    /// <inheritdoc />
    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is ApplicationDbContext context)
            await DispatchAndFinalizeAsync(context, cancellationToken).ConfigureAwait(false);

        return await base.SavedChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The synchronous path cannot await the in-process dispatcher, so it relies entirely on
    /// the outbox: captured events are cleared from their aggregates (so a later async save
    /// cannot re-capture them as duplicates) and their rows stay unprocessed for the
    /// <see cref="OutboxProcessor"/> to deliver. Contexts without outbox support, and hosts running
    /// with the outbox disabled, keep the no-op so a later async save can still deliver
    /// their events: with no rows written there is nothing for a processor to pick up, so clearing
    /// the events here would lose them outright.
    /// </remarks>
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (_outboxEnabled
            && eventData.Context is ApplicationDbContext { Engine.Capabilities.IsRelational: true } context
            && StateTable.TryGetValue(context, out var state))
        {
            StateTable.Remove(context);
            RemoveCapturedEvents(state);

            if (state.LocalOutboxEntries.Count > 0 || state.HasIntegrationEvents)
                outboxSignal.Signal();
        }

        return base.SavedChanges(eventData, result);
    }

    /// <summary>
    /// Flushes any post-save work that was deferred while <paramref name="context"/> had an
    /// active transaction. Called by <see cref="MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.DbContextFactory"/>
    /// (and <see cref="ApplicationDbContext"/> on its own key-fix-up transaction) after a successful
    /// commit; a missed flush is safe while the outbox is enabled (rows stay unprocessed and the
    /// processor delivers them once their lease expires); with the outbox off nothing was written,
    /// so the deferred work is lost.
    /// </summary>
    internal static async Task FlushDeferredAsync(ApplicationDbContext context, CancellationToken cancellationToken)
    {
        if (!DeferredTable.TryGetValue(context, out var deferred))
            return;

        DeferredTable.Remove(context);

        foreach (var work in deferred)
            await work(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Defers <paramref name="work"/> until the transaction open on <paramref name="context"/>
    /// commits: <see cref="FlushDeferredAsync"/> runs it after a successful commit, in the order it
    /// was deferred, and <see cref="DropDeferred"/> discards it on rollback or an execution-strategy
    /// retry. This is the one post-commit hook for in-process delivery, shared by the save
    /// interceptor, <c>InProcessEventBus</c> and <c>BrokerEventBus</c>, so they cannot disagree on when a transactional
    /// unit's events reach their handlers. The work must not throw: it runs after the commit, where a
    /// failure can no longer roll anything back.
    /// </summary>
    /// <param name="context">The context whose open transaction the work waits for.</param>
    /// <param name="work">The post-commit work.</param>
    internal static void DeferUntilCommit(DbContext context, Func<CancellationToken, Task> work) =>
        DeferredTable.GetOrCreateValue(context).Add(work);

    /// <summary>
    /// Discards post-save work deferred for <paramref name="context"/>. Called by
    /// <see cref="MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.DbContextFactory"/>
    /// (and <see cref="ApplicationDbContext"/> on its own key-fix-up transaction) on rollback: the
    /// aggregate changes and their outbox rows rolled back with the transaction, so there is nothing
    /// to deliver, and an execution-strategy retry must not flush the aborted attempt's events.
    /// </summary>
    internal static void DropDeferred(DbContext context) => DeferredTable.Remove(context);

    /// <summary>
    /// Excludes exactly <paramref name="entities"/> from event capture on <paramref name="context"/>
    /// until <see cref="EndCaptureExclusion"/> runs. Called by
    /// <see cref="MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.DbContextFactory"/> for the entries it
    /// hides from an IDENTITY_INSERT round: those rows are not written this round, so capturing
    /// their events here would persist and clear them ahead of the insert that justifies them.
    /// The round that really writes them captures them.
    /// </summary>
    /// <remarks>
    /// Instance-scoped on purpose. Excluding by entity STATE instead (skipping every Unchanged
    /// aggregate) would also drop events raised on an already-saved aggregate, which is how the
    /// identity module publishes its registration events.
    /// </remarks>
    /// <param name="context">The context whose next save must skip these entities.</param>
    /// <param name="entities">The aggregate instances to skip; an empty set clears any exclusion.</param>
    internal static void BeginCaptureExclusion(DbContext context, IReadOnlyCollection<object> entities)
    {
        if (entities.Count == 0)
        {
            CaptureExclusionTable.Remove(context);
            return;
        }

        CaptureExclusionTable.AddOrUpdate(context, new HashSet<object>(entities, ReferenceEqualityComparer.Instance));
    }

    /// <summary>
    /// Ends the exclusion started by <see cref="BeginCaptureExclusion"/>, so the next save on
    /// <paramref name="context"/> captures every aggregate's events again.
    /// </summary>
    /// <param name="context">The context to restore to normal capture.</param>
    internal static void EndCaptureExclusion(DbContext context) => CaptureExclusionTable.Remove(context);

    /// <summary>
    /// Captures domain events from aggregate roots and serializes them to the outbox table
    /// so they are persisted in the same transaction as the aggregate changes.
    /// </summary>
    /// <param name="context">The context whose tracked aggregates are being saved.</param>
    /// <param name="outboxEnabled">
    /// Whether this host writes outbox rows at all. <see langword="false"/> takes the same branch as
    /// a context with no outbox table: every captured event is dispatched in-process and nothing is
    /// persisted.
    /// </param>
    /// <param name="localLease">
    /// The lease local-event rows are inserted under, or <see langword="null"/> to insert them
    /// unleased. A leased row is skipped by every replica's <see cref="OutboxProcessor"/> while this
    /// process dispatches the event in-process, so no poller delivers it a second time meanwhile.
    /// Integration-event rows are never leased: nothing in-process delivers them.
    /// </param>
    private void CaptureEventsAndPersistToOutbox(ApplicationDbContext context, bool outboxEnabled, LocalLease? localLease)
    {
        // A previous SavingChanges that never reached SavedChanges (a failed save, then an
        // execution-strategy retry of the same operation) left its outbox rows tracked as Added
        // and its events still on the aggregates. Re-capturing on top of that would write a
        // second row per event, so the retry would publish every integration event twice.
        DiscardAbandonedCapture(context);

        // Snapshot each aggregate's events now: the flush removes exactly these, so anything a
        // handler raises during dispatch survives instead of being cleared along with them.
        // Entries the factory hid from this IDENTITY_INSERT round are skipped: their rows are not
        // written yet, so their events belong to the round that writes them.
        _ = CaptureExclusionTable.TryGetValue(context, out var excluded);

        var captures = context.ChangeTracker.Entries<IAggregateRoot>()
            .Where(e => e.Entity.DomainEvents is { Count: > 0 }
                && (excluded is null || !excluded.Contains(e.Entity)))
            .Select(e => new AggregateCapture(e, [.. e.Entity.DomainEvents]))
            .ToArray();

        if (captures.Length == 0)
            return;

        var domainEvents = captures.SelectMany(c => c.Events).ToArray();

        IDomainEvent[] localEvents;
        var hasIntegrationEvents = false;

        // Read ONCE per save, through the live accessor the scoped context factory assigned: this
        // singleton and the context's root provider cannot reach a scoped service. One save is one
        // scope's work, so its rows and the scopes its handlers open all carry this origin.
        var origin = context.CurrentOutboxOrigin;
        var localOutboxEntries = new List<OutboxMessage>(domainEvents.Length);
        var addedOutboxEntries = new List<OutboxMessage>(domainEvents.Length);

        if (context.Engine.Capabilities.IsRelational && outboxEnabled)
        {
            // Integration events get outbox rows but no in-process dispatch: the rows stay
            // unprocessed and the OutboxProcessor publishes them via IMessageBus. Local events
            // get rows AND fast-path in-process dispatch (rows marked processed on success).
            var locals = new List<IDomainEvent>(domainEvents.Length);
            // A local event nothing in this host handles gets no row and no dispatch (see NeedsOutboxRow).
            foreach (var domainEvent in domainEvents.Where(NeedsOutboxRow))
            {
                var entry = OutboxMessage.FromDomainEvent(domainEvent, origin);

                if (domainEvent is IIntegrationEvent)
                {
                    hasIntegrationEvents = true;
                }
                else
                {
                    ApplyLocalLease(entry, localLease);
                    locals.Add(domainEvent);
                    localOutboxEntries.Add(entry);
                }

                // EF DbSet.Add is intentionally synchronous (in-memory); AddAsync is only for special value generators (EF guidance).
                context.Set<OutboxMessage>().Add(entry);
                addedOutboxEntries.Add(entry);
            }

            localEvents = [.. locals];
        }
        else
        {
            // No outbox table (e.g. Cosmos), or an outbox this host turned off: nothing can carry
            // integration events to a processor, so dispatch everything in-process. For the
            // in-process transport that is not a degradation, it is the whole delivery path.
            localEvents = domainEvents;
        }

        var state = new CapturedState(captures, localEvents, localOutboxEntries, addedOutboxEntries, hasIntegrationEvents, localLease?.Token, origin);
        StateTable.AddOrUpdate(context, state);
    }

    /// <summary>
    /// Whether a captured event is written to the outbox. Integration events always are: their
    /// handlers live wherever the transport delivers them. A local event is written only when this
    /// host has a handler for it, asked of <see cref="DomainEventDispatcher"/>, which owns the
    /// exact-type dispatch rule and caches the answer per type; without one its row would only be
    /// inserted, dispatched to nothing and marked processed. Any other
    /// <see cref="IDomainEventDispatcher"/> may route by its own rule, so every local event keeps its row.
    /// </summary>
    private bool NeedsOutboxRow(IDomainEvent domainEvent) =>
        domainEvent is IIntegrationEvent
        || domainEventDispatcher is not DomainEventDispatcher dispatcher
        || dispatcher.HasDomainEventHandlers(domainEvent.GetType());

    /// <summary>Leases a fresh local row; a null <paramref name="localLease"/> leaves it unleased.</summary>
    private static void ApplyLocalLease(OutboxMessage entry, LocalLease? localLease)
    {
        if (localLease is not { } lease)
            return;

        entry.LockedUntil = lease.Until;
        entry.LockToken = lease.Token;
    }

    /// <summary>A fresh lease for the local rows of one save: now plus <c>Outbox:LeaseSeconds</c>, under a new token.</summary>
    private LocalLease NewLocalLease() =>
        new(_timeProvider.GetUtcNow().UtcDateTime.AddSeconds(_localLeaseSeconds), Guid.NewGuid());

    /// <summary>
    /// Detaches the outbox rows written by a capture whose save never completed, so the next
    /// capture starts clean. Without this a retried operation accumulates one outbox row per
    /// attempt for every event it raises.
    /// </summary>
    /// <remarks>
    /// Only the rows that capture itself added are detached, matched by reference. This interceptor
    /// is not the only outbox writer: <c>BrokerEventBus</c> and <c>InProcessEventBus</c> add rows on
    /// the same context. Their rows are still pending work owed by the operation, so a retry must
    /// save them once rather than lose them with the abandoned capture.
    /// </remarks>
    private static void DiscardAbandonedCapture(ApplicationDbContext context)
    {
        if (!StateTable.TryGetValue(context, out var abandoned))
            return;

        StateTable.Remove(context);

        // Covers integration-event rows too, which LocalOutboxEntries does not list because they
        // are deliberately never dispatched in-process.
        foreach (var row in abandoned.AddedOutboxEntries)
        {
            var entry = context.Entry(row);
            if (entry.State == EntityState.Added)
                entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Consumes the captured state after a successful save: defers when a transaction is
    /// active (delivery must not precede commit), otherwise flushes immediately.
    /// </summary>
    private Task DispatchAndFinalizeAsync(ApplicationDbContext context, CancellationToken cancellationToken)
    {
        if (!StateTable.TryGetValue(context, out var state))
            return Task.CompletedTask;

        StateTable.Remove(context);

        if (context.Database.CurrentTransaction is not null)
        {
            // Events are cleared NOW so a second save inside the same transaction cannot
            // re-capture them; the captured copies carry everything the flush needs.
            RemoveCapturedEvents(state);
            DeferUntilCommit(context, ct => FlushStateAsync(context, state, ct));
            return Task.CompletedTask;
        }

        return FlushStateAsync(context, state, cancellationToken);
    }

    /// <summary>
    /// Dispatches local events in-process, marks the outbox entry of every event that succeeded
    /// processed, hands the entries of the events that did not back to the outbox processor, and
    /// signals the processor for integration events (whose rows deliberately stay unprocessed).
    /// </summary>
    private async Task FlushStateAsync(ApplicationDbContext context, CapturedState state, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<OutboxMessage> delivered = state.LocalOutboxEntries;
            IReadOnlyList<OutboxMessage> undelivered = [];

            if (state.LocalEvents.Length > 0)
            {
                if (state.LocalOutboxEntries.Count == 0)
                {
                    await InProcessDispatch.DispatchUnbackedAsync(domainEventDispatcher, logger, state.LocalEvents, state.Origin, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    // LocalEvents and LocalOutboxEntries are built together in capture order, one entry per event.
                    (delivered, undelivered) = await InProcessDispatch.DispatchBackedAsync(
                        domainEventDispatcher, logger, state.LocalEvents, state.LocalOutboxEntries, state.Origin, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            RemoveCapturedEvents(state);

            await OutboxFinalizer.MarkProcessedAsync(context, delivered, _timeProvider, cancellationToken).ConfigureAwait(false);

            if (undelivered.Count > 0)
            {
                // Release the lease the failed (and held-back) rows were inserted under, so the
                // processor can take them once the processing delay has elapsed rather than after
                // the full lease, then signal it to pick them up.
                await InProcessDispatch.ReleaseLeaseAsync(context, undelivered, state.LocalLeaseToken, logger).ConfigureAwait(false);
                outboxSignal.Signal();
            }
            else if (state.HasIntegrationEvents)
            {
                outboxSignal.Signal();
            }
        }
#pragma warning disable CA1031 // In-process dispatch must not fail the committed save: the lease is released so the outbox processor retries
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Reached only by a cancellation or a failed finalize: a handler failure is settled per
            // event inside InProcessDispatch.DispatchBackedAsync. Neither outcome was recorded, so
            // every local row of the save goes back to the processor (a row already stamped processed
            // is unaffected by the release, and its handlers do not run again).
            LogDispatchError(logger, ex);
            await InProcessDispatch.ReleaseLeaseAsync(context, state.LocalOutboxEntries, state.LocalLeaseToken, logger).ConfigureAwait(false);

            if (state.LocalOutboxEntries.Count > 0 || state.HasIntegrationEvents)
                outboxSignal.Signal();
        }
        finally
        {
            // Idempotent — covers the dispatch-failure path.
            RemoveCapturedEvents(state);
        }
    }

    /// <summary>
    /// Removes exactly the events this save captured. Clearing the aggregates wholesale would also
    /// discard anything a handler raised on the same aggregate during in-process dispatch: those
    /// events arrive after the capture and would be wiped before any later capture could see them,
    /// so they would never dispatch and never reach the outbox.
    /// </summary>
    private static void RemoveCapturedEvents(CapturedState state)
    {
        foreach (var capture in state.Captures)
            capture.Entry.Entity.RemoveDomainEvents(capture.Events);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "In-process domain event dispatch failed; the outbox processor will retry")]
    private static partial void LogDispatchError(ILogger logger, Exception exception);

    /// <summary>One tracked aggregate root and the exact events captured from it for this save.</summary>
    /// <param name="Entry">The tracked aggregate root.</param>
    /// <param name="Events">The events snapshotted at capture time, removed again after dispatch.</param>
    private sealed record AggregateCapture(
        Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<IAggregateRoot> Entry,
        IDomainEvent[] Events);

    /// <summary>Holds state captured before save that is consumed after save.</summary>
    /// <param name="Captures">The aggregate roots whose events were captured, each with its snapshot.</param>
    /// <param name="LocalEvents">Events to dispatch in-process (excludes integration events on outbox-enabled contexts).</param>
    /// <param name="LocalOutboxEntries">Outbox rows backing <paramref name="LocalEvents"/>, marked processed after successful dispatch.</param>
    /// <param name="AddedOutboxEntries">Every outbox row this capture added (local and integration), detached by reference if the save is abandoned.</param>
    /// <param name="HasIntegrationEvents">Whether any captured event routes through the outbox to <c>IMessageBus</c>.</param>
    /// <param name="LocalLeaseToken">The token <paramref name="LocalOutboxEntries"/> were leased under, or null when they were inserted unleased.</param>
    /// <param name="Origin">The ambient context of the scope that saved, handed to the scopes the handlers open.</param>
    private sealed record CapturedState(
        AggregateCapture[] Captures,
        IDomainEvent[] LocalEvents,
        List<OutboxMessage> LocalOutboxEntries,
        List<OutboxMessage> AddedOutboxEntries,
        bool HasIntegrationEvents,
        Guid? LocalLeaseToken,
        OutboxOrigin Origin);

    /// <summary>The lease one save's local rows are inserted under.</summary>
    /// <param name="Until">When the lease expires and pollers may take the rows.</param>
    /// <param name="Token">The token the release on a failed dispatch is guarded by.</param>
    private readonly record struct LocalLease(DateTime Until, Guid Token);
}
