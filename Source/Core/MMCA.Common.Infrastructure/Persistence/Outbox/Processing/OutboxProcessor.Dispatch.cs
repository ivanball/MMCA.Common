using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Messaging;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

public sealed partial class OutboxProcessor
{
    /// <summary>
    /// Dispatches each eligible message, marking successes as processed, dead-lettering terminal
    /// failures (retry budget spent: <c>ProcessedOn</c> left null, <c>DeadLetteredOn</c> stamped) and
    /// incrementing retry counts on failure. Returns whether any message made progress
    /// (dispatched or dead-lettered) this cycle.
    /// </summary>
    /// <remarks>
    /// Each row's captured context (user, roles, tenant, correlation id) is restored onto a FRESH
    /// scope per row, created for the batch's target, BEFORE the row is published or dispatched, so
    /// one row's identity can never answer for another's. A fresh scope is what lets the tenant
    /// change between rows: the tenant context refuses a change once resolved, so on one shared
    /// scope every later row of a shared-target batch would run under the first row's tenant. The row
    /// scope carries the original request's identity across the hop: <c>BrokerMessageBus</c> reads
    /// the restored values through the row scope's services when it stamps its headers, and the
    /// in-process path (<c>InProcessMessageBus</c> to <see cref="IDomainEventDispatcher"/>) gets the
    /// right ambient context for free. The cycle scope's context holds the claimed rows and writes
    /// the lease renewals and outcomes; only delivery moves to the row scope.
    /// <para>
    /// The claim lease covers the whole batch, so a slow batch could outlive it and let another
    /// replica claim a later row while this one is still busy. Before each row is dispatched the
    /// remaining lease is checked against the clock, and once less than half of
    /// <c>Outbox:LeaseSeconds</c> is left the buffered stamps are flushed and every row of the batch
    /// not yet dispatched is renewed in one statement guarded on this batch's lock token. A row that
    /// renewal finds under another token is skipped. A lease that lapses during one long dispatch is
    /// therefore caught by the next check, which renews or skips every remaining row before another
    /// goes out.
    /// </para>
    /// <para>
    /// A failed row's retry state is written the guarded way as soon as the row is done. Delivered
    /// rows are buffered and stamped processed by one guarded set-based update per flush: at the end
    /// of the batch, before a lease renewal, and on every early exit (under
    /// <see cref="ShutdownStampTimeout"/>), so a replica that lost a row mid-dispatch drops its stale
    /// stamp instead of overwriting the new owner's, and a shutdown does not cost the rows already
    /// delivered their stamps.
    /// </para>
    /// </remarks>
    /// <param name="context">The cycle scope's context holding the claimed rows.</param>
    /// <param name="messages">The claimed rows to deliver.</param>
    /// <param name="target">The target the batch was claimed from; each row scope is created for it.</param>
    /// <param name="lockToken">This batch's claim token, which every renewal and stamp is guarded by.</param>
    /// <param name="claimLeaseUntil">The lease expiry the claim wrote for this batch.</param>
    /// <param name="cancellationToken">Cancels the batch.</param>
    private async Task<bool> DispatchMessagesAsync(
        ApplicationDbContext context,
        List<OutboxMessage> messages,
        TenantDataSourceTarget target,
        Guid lockToken,
        DateTime claimLeaseUntil,
        CancellationToken cancellationToken)
    {
        var batch = new ClaimedBatch(messages, lockToken, claimLeaseUntil);
        var batchCompleted = false;

        try
        {
            var processedAny = await DispatchRowsAsync(context, batch, target, cancellationToken).ConfigureAwait(false);
            await FlushDeliveredAsync(context, batch, cancellationToken).ConfigureAwait(false);
            batchCompleted = true;
            return processedAny;
        }
        finally
        {
            if (!batchCompleted)
            {
                await FlushDeliveredOnExitAsync(context, batch).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Dispatches the rows of <paramref name="batch"/> in order (see <see cref="DispatchMessagesAsync"/>):
    /// renews the lease when it is due, skips a row the renewal found lost, delivers each row on its
    /// own scope, then buffers a delivered row for the batched stamp or writes a failed row's retry
    /// state. Returns whether any row made progress.
    /// </summary>
    private async Task<bool> DispatchRowsAsync(
        ApplicationDbContext context,
        ClaimedBatch batch,
        TenantDataSourceTarget target,
        CancellationToken cancellationToken)
    {
        var source = target.Source;
        var processedAny = false;

        // Log-once latch for this batch: an open circuit rejects every remaining row in the same
        // instant, and 50 identical Warning lines per cycle is noise an operator learns to filter.
        // The per-row signal stays on the metric (BrokerMetrics.CircuitOpenCounter).
        var circuitOpenLogged = false;

        for (var index = 0; index < batch.Messages.Count; index++)
        {
            var message = batch.Messages[index];

            if (!await RenewLeaseIfDueAsync(context, batch, index, cancellationToken).ConfigureAwait(false))
            {
                LogLeaseLostBeforeDispatch(logger, message.Id);
                continue;
            }

            using var activity = StartOutboxActivity(message, source);

            var delivered = false;

            // Tenant-owned targets keep their tenant; the shared target starts unresolved, so the
            // restore below can set this row's tenant (or leave it unset for a tenantless row). The
            // scope only carries the delivery, so it is disposed before the outcome is written
            // through the cycle context.
            using (var rowScope = scopeFactory.CreateTenantScope(target))
            {
                try
                {
                    // Before anything reads the scope: the publish path stamps headers from these
                    // services and the in-process path hands them to the handlers. The handle keeps the
                    // origin published for scopes the handlers open themselves, until this row is done.
                    using var origin = Context.AmbientOrigin.RestoreRow(
                        rowScope.ServiceProvider,
                        Messaging.OriginSigning.OriginHop.Outbox,
                        message.Id,
                        message.EventType,
                        message.Payload,
                        message.UserId,
                        message.UserRoles,
                        message.UserPermissions,
                        message.TenantId,
                        message.CorrelationId,
                        OutboxPrincipalAuthenticationType);

                    var domainEvent = message.DeserializeEvent();
                    if (domainEvent is null)
                    {
                        processedAny |= HandleUnresolvableType(message);
                    }
                    else
                    {
                        await DeliverAsync(domainEvent, rowScope.ServiceProvider, cancellationToken).ConfigureAwait(false);
                        delivered = true;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Host shutdown, not a delivery failure. Falling into the generic handler below
                    // would increment RetryCount and stamp LastError on this message and, since every
                    // later await fails the same way, on the whole remainder of the batch: a graceful
                    // restart could dead-letter messages that were never actually attempted.
                    throw;
                }
#pragma warning disable CA1031 // Any delivery failure is charged to the message as a retry, never allowed to stop the batch
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    circuitOpenLogged = ApplyDeliveryFailure(message, ex, activity, source.ToString(), circuitOpenLogged);
                }
            }

            // Outside the try on purpose: a database failure while recording the outcome is not a
            // delivery failure, so it must not be charged to the row as a retry. It propagates and
            // fails the source for this cycle. A delivered row only joins the stamp buffer; a failed
            // row's retry state is written now, and a shutdown signalled mid-delivery does not skip
            // that write (see RecordFailureOutcomeAsync).
            processedAny |= delivered;
            await RecordOutcomeAsync(context, batch, message, delivered, cancellationToken).ConfigureAwait(false);

            // A shutdown signalled while this row was in flight stops the batch here, after the row's
            // outcome is recorded; DispatchMessagesAsync then stamps the rows already delivered.
            cancellationToken.ThrowIfCancellationRequested();
        }

        return processedAny;
    }

    /// <summary>
    /// Delivers one deserialized event. Integration events route through <see cref="IMessageBus"/>
    /// so the registered transport (in-process for the monolith, a broker transport for extracted
    /// services) determines delivery; pure domain events keep the in-process dispatch.
    /// </summary>
    private async Task DeliverAsync(IDomainEvent domainEvent, IServiceProvider rowServices, CancellationToken cancellationToken)
    {
        if (domainEvent is IIntegrationEvent integrationEvent)
        {
            var messageBus = rowServices.GetRequiredService<IMessageBus>();

            // Only the IMessageBus publish is wrapped. With broker messaging that is the broker hop;
            // on a monolith the default InProcessMessageBus runs the integration-event handlers
            // in-process inside this breaker, so failing handlers can open it too. The pure
            // domain-event branch below is not wrapped: it is a direct method call into this same
            // process with no transport to be dead.
            await _brokerPublishPipeline.ExecuteAsync(
                static async (state, ct) =>
                    await state.Bus.PublishAsync(state.Event, ct).ConfigureAwait(false),
                (Bus: messageBus, Event: integrationEvent),
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var dispatcher = rowServices.GetRequiredService<IDomainEventDispatcher>();
            await dispatcher.DispatchAsync([domainEvent], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts a new <see cref="Activity"/> linked to the original request's trace context
    /// stored in the outbox message. Returns <see langword="null"/> when no trace context
    /// was captured (no activity was current when the row was written).
    /// <para>
    /// The parent carries the STORED trace flags (null reads as <see cref="ActivityTraceFlags.None"/>)
    /// and is marked remote, so a parent-based sampler records the delivery span exactly when the
    /// raising request was sampled. A hardcoded recorded flag would export a processor span for every
    /// request the sampler had dropped: an orphan trace joined to nothing.
    /// </para>
    /// </summary>
    private static Activity? StartOutboxActivity(OutboxMessage message, DataSourceKey source)
    {
        if (string.IsNullOrEmpty(message.TraceId) || string.IsNullOrEmpty(message.SpanId))
        {
            return null;
        }

        var parentContext = new ActivityContext(
            ActivityTraceId.CreateFromString(message.TraceId),
            ActivitySpanId.CreateFromString(message.SpanId),
            (ActivityTraceFlags)(message.TraceFlags ?? 0),
            isRemote: true);

        var activity = OutboxActivitySource.StartActivity(
            "OutboxProcess",
            ActivityKind.Consumer,
            parentContext);

        activity?.SetTag("messaging.outbox.message_id", message.Id.ToString());
        activity?.SetTag("messaging.outbox.event_type", message.EventType);
        activity?.SetTag("messaging.outbox.data_source", source.ToString());

        return activity;
    }
}
