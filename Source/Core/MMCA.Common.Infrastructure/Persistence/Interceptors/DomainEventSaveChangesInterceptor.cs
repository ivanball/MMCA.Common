using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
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
///   retried once the lease expires.</item>
///   <item><b>Integration events</b> (<see cref="IIntegrationEvent"/>) are NOT dispatched
///   in-process: their outbox rows stay unprocessed and the <see cref="OutboxProcessor"/>
///   publishes them via <c>IMessageBus</c>, so the registered transport (in-process for the
///   monolith, broker for extracted services) determines delivery. This makes
///   <c>AddDomainEvent(integrationEvent)</c> broker-correct: before this routing, such events
///   were dispatched locally and marked processed, silently never reaching the wire.</item>
/// </list>
/// <para>
/// When the save runs inside an active transaction (the Transactional decorator path), all
/// post-save work is <b>deferred until after commit</b>: <see cref="MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.DbContextFactory"/>
/// calls <see cref="FlushDeferredAsync"/> after a successful commit and
/// <see cref="DropDeferred"/> on rollback. This keeps handler side effects (email, cache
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
    /// Post-save work deferred until the surrounding transaction commits, keyed by context.
    /// Entries carry the owning interceptor instance so the factory can flush through a
    /// static entry point without a DI edge back to this type.
    /// </summary>
    private static readonly ConditionalWeakTable<DbContext, List<DeferredDispatch>> DeferredTable = [];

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
    /// the outbox: captured events are cleared from their aggregates (preventing the duplicate
    /// re-capture a later async save used to produce) and their rows stay unprocessed for the
    /// <see cref="OutboxProcessor"/> to deliver. Contexts without outbox support, and hosts running
    /// with the outbox disabled, keep the legacy no-op so a later async save can still deliver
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
    /// active transaction. Called by <see cref="MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.DbContextFactory"/> after a successful
    /// commit; a missed flush is safe (rows stay unprocessed and the outbox delivers them once
    /// their lease expires).
    /// </summary>
    internal static async Task FlushDeferredAsync(ApplicationDbContext context, CancellationToken cancellationToken)
    {
        if (!DeferredTable.TryGetValue(context, out var deferred))
            return;

        DeferredTable.Remove(context);

        foreach (var dispatch in deferred)
            await dispatch.Owner.FlushStateAsync(context, dispatch.State, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Discards post-save work deferred for <paramref name="context"/>. Called by
    /// <see cref="MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.DbContextFactory"/> on rollback: the aggregate changes and their
    /// outbox rows rolled back with the transaction, so there is nothing to deliver — and an
    /// execution-strategy retry must not flush the aborted attempt's events.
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
    private static void CaptureEventsAndPersistToOutbox(ApplicationDbContext context, bool outboxEnabled, LocalLease? localLease)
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
        var localOutboxEntries = new List<OutboxMessage>(domainEvents.Length);

        if (context.Engine.Capabilities.IsRelational && outboxEnabled)
        {
            // Integration events get outbox rows but no in-process dispatch: the rows stay
            // unprocessed and the OutboxProcessor publishes them via IMessageBus. Local events
            // get rows AND fast-path in-process dispatch (rows marked processed on success).
            //
            // The ambient context is read ONCE per save, through the live accessor the scoped
            // context factory assigned: this interceptor is a singleton and the only provider the
            // context carries is the root one, so a scoped service is not reachable from here. Every
            // row of the save carries the same origin, which is correct by construction (one save is
            // one scope's work).
            var origin = context.CurrentOutboxOrigin;
            var locals = new List<IDomainEvent>(domainEvents.Length);
            foreach (var domainEvent in domainEvents)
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

        var state = new CapturedState(captures, localEvents, localOutboxEntries, hasIntegrationEvents, localLease?.Token);
        StateTable.AddOrUpdate(context, state);
    }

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
    private static void DiscardAbandonedCapture(ApplicationDbContext context)
    {
        if (!StateTable.TryGetValue(context, out _))
            return;

        StateTable.Remove(context);

        // Every Added OutboxMessage on this context came from that abandoned capture: this
        // interceptor is the only writer of outbox rows, and a completed save leaves none Added.
        // Detaching covers integration-event rows too, which the state does not list because they
        // are deliberately never dispatched in-process.
        foreach (var entry in context.ChangeTracker.Entries<OutboxMessage>()
            .Where(e => e.State == EntityState.Added)
            .ToArray())
        {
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
            DeferredTable.GetOrCreateValue(context).Add(new DeferredDispatch(this, state));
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
                    await DispatchUnbackedAsync(state.LocalEvents, cancellationToken).ConfigureAwait(false);
                else
                    (delivered, undelivered) = await DispatchBackedAsync(state, cancellationToken).ConfigureAwait(false);
            }

            RemoveCapturedEvents(state);

            await OutboxFinalizer.MarkProcessedAsync(context, delivered, _timeProvider, cancellationToken).ConfigureAwait(false);

            if (undelivered.Count > 0)
            {
                // Release the lease the failed (and held-back) rows were inserted under, so the
                // processor can take them once the processing delay has elapsed rather than after
                // the full lease, then signal it to pick them up.
                await ReleaseLocalLeaseAsync(context, undelivered, state.LocalLeaseToken).ConfigureAwait(false);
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
            // event inside DispatchBackedAsync. Neither outcome was recorded, so every local row of
            // the save goes back to the processor (a row already stamped processed is unaffected by
            // the release, and its handlers do not run again).
            LogDispatchError(logger, ex);
            await ReleaseLocalLeaseAsync(context, state.LocalOutboxEntries, state.LocalLeaseToken).ConfigureAwait(false);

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
    /// Dispatches outbox-backed local events one at a time and reports each one's outcome, so the
    /// caller finalizes exactly the events that succeeded (G4-2). Before this, one call dispatched the
    /// whole save and stopped at the first throwing event; nothing was marked processed, so the
    /// outbox processor re-ran the handlers of every event BEFORE the failure and the events after
    /// it waited for a poll they did not need.
    /// <para>
    /// A failure stops only the later events that share the failed event's ordering key
    /// (<see cref="IHasOrderingKey"/>): they are handed to the processor unattempted, behind their
    /// predecessor, because running them now would deliver that key out of order. Unkeyed events and
    /// other keys carry on. The isolation is per event, not per handler, exactly as on the unbacked
    /// path. A cancellation is not a delivery failure and propagates.
    /// </para>
    /// </summary>
    /// <returns>The outbox entries of the events that succeeded, and of those that failed or were held back.</returns>
    private async Task<(IReadOnlyList<OutboxMessage> Delivered, IReadOnlyList<OutboxMessage> Undelivered)> DispatchBackedAsync(
        CapturedState state,
        CancellationToken cancellationToken)
    {
        // LocalEvents and LocalOutboxEntries are built together in capture order, one entry per event.
        List<OutboxMessage> delivered = [with(state.LocalOutboxEntries.Count)];
        List<OutboxMessage> undelivered = [];
        HashSet<string>? failedKeys = null;

        for (var i = 0; i < state.LocalEvents.Length; i++)
        {
            var domainEvent = state.LocalEvents[i];
            var entry = state.LocalOutboxEntries[i];

            if (entry.OrderingKey is { } heldKey && failedKeys?.Contains(heldKey) == true)
            {
                undelivered.Add(entry);
                continue;
            }

            try
            {
                await domainEventDispatcher.DispatchAsync([domainEvent], cancellationToken).ConfigureAwait(false);
                delivered.Add(entry);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogLocalEventDispatchFailed(logger, domainEvent.GetType().Name, ex);
                undelivered.Add(entry);

                if (entry.OrderingKey is { } failedKey)
                    (failedKeys ??= [with(StringComparer.Ordinal)]).Add(failedKey);
            }
        }

        return (delivered, undelivered);
    }

    /// <summary>
    /// Dispatches events that no outbox row backs (the outbox is off, or the engine is not
    /// relational) one at a time. Nothing retries such an event, so one throwing handler must not
    /// take the later events of the save down with it: each failure is logged at Error, naming the
    /// event type, and the next event still dispatches. The isolation is per event, not per handler:
    /// the dispatcher runs one event's handlers in sequence, so a throwing handler still skips the
    /// handlers registered after it for that same event. A host whose handlers must all run, or run
    /// again, enables the outbox.
    /// </summary>
    private async Task DispatchUnbackedAsync(IDomainEvent[] events, CancellationToken cancellationToken)
    {
        foreach (var domainEvent in events)
        {
            try
            {
                await domainEventDispatcher.DispatchAsync([domainEvent], cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // An unbacked domain event's handler failure is logged; the save already committed
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogUnbackedDispatchFailed(logger, domainEvent.GetType().Name, ex);
            }
        }
    }

    /// <summary>
    /// Clears the lease on the given local rows of this save, guarded by the save's lease token.
    /// Best effort: when it fails the rows simply wait out the lease, and a failure here must not
    /// escape the save that already committed. <see cref="CancellationToken.None"/> on purpose,
    /// because a dispatch that failed by cancellation still has to hand its rows back.
    /// </summary>
    private async Task ReleaseLocalLeaseAsync(ApplicationDbContext context, IReadOnlyList<OutboxMessage> entries, Guid? localLeaseToken)
    {
        if (localLeaseToken is not { } leaseToken || entries.Count == 0)
            return;

        try
        {
            await OutboxFinalizer.ReleaseLeaseAsync(context, entries, leaseToken, CancellationToken.None)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Lease release is best-effort: the lease expires on its own
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogLeaseReleaseFailed(logger, ex);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "In-process dispatch of domain event {EventType} failed; the outbox processor will retry it")]
    private static partial void LogLocalEventDispatchFailed(ILogger logger, string eventType, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "In-process domain event {EventType} dispatch failed and no outbox row backs it (outbox disabled or non-relational engine): the event is not retried")]
    private static partial void LogUnbackedDispatchFailed(ILogger logger, string eventType, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not release the outbox lease after a failed in-process dispatch; the outbox processor will retry once the lease expires")]
    private static partial void LogLeaseReleaseFailed(ILogger logger, Exception exception);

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
    /// <param name="HasIntegrationEvents">Whether any captured event routes through the outbox to <c>IMessageBus</c>.</param>
    /// <param name="LocalLeaseToken">The token <paramref name="LocalOutboxEntries"/> were leased under, or null when they were inserted unleased.</param>
    private sealed record CapturedState(
        AggregateCapture[] Captures,
        IDomainEvent[] LocalEvents,
        List<OutboxMessage> LocalOutboxEntries,
        bool HasIntegrationEvents,
        Guid? LocalLeaseToken);

    /// <summary>The lease one save's local rows are inserted under.</summary>
    /// <param name="Until">When the lease expires and pollers may take the rows.</param>
    /// <param name="Token">The token the release on a failed dispatch is guarded by.</param>
    private readonly record struct LocalLease(DateTime Until, Guid Token);

    /// <summary>A unit of post-commit work: the interceptor that captured it plus its state.</summary>
    private sealed record DeferredDispatch(DomainEventSaveChangesInterceptor Owner, CapturedState State);
}
