using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Messaging;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Polling;
using MMCA.Common.Shared.Resilience;
using Polly;
using Polly.CircuitBreaker;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

/// <summary>
/// Background service that polls the outbox tables for unprocessed rows and delivers them:
/// integration events are published through <see cref="IMessageBus"/>, and other domain events are
/// dispatched via <see cref="IDomainEventDispatcher"/>. For integration events this processor is
/// the delivery path (they are never dispatched in-process at save time). For local domain events
/// it is a safety net: they are normally dispatched in-process immediately after persistence, and
/// if that dispatch fails (e.g. process crash), this processor retries them.
/// <para>
/// Every relational physical data source in use by this host has its own
/// <c>OutboxMessages</c> table; each polling cycle drains them all. A host therefore only
/// processes the outboxes of its own databases — services with separate databases never race
/// for each other's messages.
/// </para>
/// <para>
/// Delivery is at-least-once. A failed row's retry or dead-letter state is written as soon as that
/// row is done; delivered rows are buffered and stamped processed together, by one set-based update
/// per flush, at the end of the batch, before any lease renewal, and on every early exit (a
/// shutdown, a failed write). Every write is guarded on this replica's lease token, and the lease is
/// renewed for the rest of the batch, in one statement, once less than half of it remains. So a
/// batch that outlives its lease never has a row another replica has taken over stamped by the
/// replica that lost it, and a row found lost at a renewal is not dispatched again. A shutdown
/// signalled while a row is in flight still records the outcomes of the rows already done, under
/// its own short budget, before the shutdown continues. The rows delivered since the last flush are
/// redelivered after a crash (or when the exit flush fails), once their lease expires after
/// <c>Outbox:LeaseSeconds</c> (300s by default), because the poll skips leased rows.
/// </para>
/// </summary>
/// <param name="scopeFactory">Factory for the per-target cycle scope and the fresh per-row delivery scope.</param>
/// <param name="logger">Logger for processing diagnostics.</param>
/// <param name="outboxOptions">Configurable outbox processing settings.</param>
/// <param name="outboxSignal">Signal to wait on between polling cycles for immediate wakeup.</param>
/// <param name="tableTargets">
/// Decides which databases hold an outbox table this host drains, including each tenant that keeps
/// its own copy of a source (whose outbox nothing else would drain).
/// </param>
/// <param name="timeProvider">Clock abstraction for the startup delay and lease/eligibility timestamps;
/// injected so tests can drive the loop deterministically.</param>
public sealed partial class OutboxProcessor(
    IServiceScopeFactory scopeFactory,
    ILogger<OutboxProcessor> logger,
    IOptions<OutboxSettings> outboxOptions,
    IOutboxSignal outboxSignal,
    FrameworkTableTargets tableTargets,
    TimeProvider timeProvider) : BackgroundService
{
    private readonly OutboxSettings _settings = outboxOptions.Value;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly BackgroundWorkGate _gate = new(scopeFactory, BackgroundWorkKinds.Outbox, nameof(OutboxProcessor), timeProvider, logger);

    /// <summary>
    /// Name of the per-cycle poll activity wrapping the outbox fetch query. Must stay in sync
    /// with <c>OutboxPollFilterProcessor</c> in MMCA.Common.Aspire, which suppresses these spans
    /// and their SqlClient children from telemetry export (Aspire has no project references, so
    /// the string is deliberately duplicated there).
    /// </summary>
    internal const string PollActivityName = "OutboxPoll";

    /// <summary>
    /// Authentication type stamped on the identity rebuilt from a row before delivery. It is what
    /// makes <c>IsAuthenticated</c> true, and it names the hop the identity came back from.
    /// </summary>
    internal const string OutboxPrincipalAuthenticationType = "Outbox";

    /// <summary>Width of the <c>LastError</c> column; longer failure text is truncated to fit (the siblings' constant).</summary>
    private const int MaxErrorLength = 4000;

    /// <summary>
    /// Most ids one batched stamp or renewal statement carries, well under SQL Server's 2100-parameter
    /// limit; a larger <c>Outbox:BatchSize</c> is written in chunks of this size.
    /// </summary>
    private const int MaxIdsPerStatement = 500;

    /// <summary>
    /// <see cref="OutboxMessage.DeadLetterReason"/> (and the dead-letter metric's <c>reason</c> tag)
    /// for a row whose retry budget ran out.
    /// </summary>
    internal const string RetriesExhaustedReason = "retries_exhausted";

    /// <summary>
    /// <see cref="OutboxMessage.DeadLetterReason"/> (and the dead-letter metric's <c>reason</c> tag)
    /// for a row whose stored event type resolved to nothing on its terminal attempt.
    /// </summary>
    internal const string TypeUnresolvableReason = "type_unresolvable";

    /// <summary>
    /// Budget for the writes made on an early exit from a batch: the flush of the buffered delivered
    /// rows (<see cref="FlushDeliveredOnExitAsync"/>) and the retry state of a row that FAILED while the
    /// host was shutting down (<see cref="RecordFailureOnShutdownAsync"/>). Deliberately short: the work
    /// is a few small UPDATEs against an already-open connection, and anything slower is a dependency
    /// that must not delay host shutdown.
    /// </summary>
    private static readonly TimeSpan ShutdownStampTimeout = TimeSpan.FromSeconds(5);

    private static readonly ActivitySource OutboxActivitySource = new("MMCA.Common.Outbox");

    /// <summary>
    /// Circuit breaker guarding the integration-event <see cref="IMessageBus"/> publish call only:
    /// the broker hop on a host that registers broker messaging, and the in-process handler
    /// dispatch on a monolith, where the default <c>InProcessMessageBus</c> calls
    /// <see cref="IDomainEventDispatcher"/> inside the breaker (never the database calls: a breaker
    /// on those would open exactly when the processor most needs to persist retry state). Tuned by
    /// <see cref="BrokerResilienceDefaults"/> and carrying NO retry strategy, because the outbox
    /// already owns retry via <c>RetryCount</c> and <see cref="ComputeRetryBackoffSeconds"/>.
    /// <para>
    /// Per instance rather than per process. A host runs one processor, so the practical scope is
    /// the same, while an instance field keeps the breaker state from leaking across the many
    /// processors a test assembly constructs in parallel: one test deliberately failing publishes
    /// would otherwise open a shared circuit under another test's feet.
    /// </para>
    /// </summary>
    private readonly ResiliencePipeline _brokerPublishPipeline = BuildBrokerPublishPipeline(timeProvider);

    /// <inheritdoc />
    /// <remarks>The loop, startup delay and smart wait are the shared <see cref="PollingLoop"/>.</remarks>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        PollingLoop.RunAsync(
            _timeProvider,
            () => GetOutboxTargets().Count > 0,
            () => LogOutboxDisabled(logger),
            ct => _gate.WaitForTurnAsync(mayRunWhileHeld: null, ct),
            async (_, ct) =>
            {
                var cycle = await ProcessPendingMessagesAsync(ct).ConfigureAwait(false);
                return (cycle.HasMoreEligibleWork, cycle.EarliestPendingOccurredOn);
            },
            ex => LogProcessingError(logger, ex),
            _settings.ProcessingDelaySeconds,
            _settings.PollingIntervalSeconds,
            outboxSignal.WaitAsync,
            stoppingToken);

    /// <summary>
    /// The units this cycle visits: every relational source this host owns (every source backing a
    /// registered entity plus the configured publish target; Cosmos has no outbox table) against the
    /// shared database, plus one extra unit per tenant that keeps its own copy of a source. A tenant
    /// database has its own <c>OutboxMessages</c> table, and nothing else opens that database, so
    /// without this its events would sit undelivered forever.
    /// </summary>
    internal IReadOnlyList<TenantDataSourceTarget> GetOutboxTargets() =>
        tableTargets.Relational(_settings.DataSource, _settings.DatabaseName);

    /// <summary>
    /// Drains every outbox source once and aggregates the per-source results: any source with
    /// more eligible work triggers an immediate re-poll, the earliest pending timestamp
    /// across all sources drives the smart wait, and the backlog observed across all sources is
    /// published to the <c>outbox.pending.depth</c> gauge.
    /// </summary>
    internal async Task<OutboxCycleResult> ProcessPendingMessagesAsync(CancellationToken cancellationToken)
    {
        var (hasMoreEligibleWork, earliestPendingOccurredOn, pendingDepth) = await PollingLoop.DrainAllAsync(
            GetOutboxTargets(),
            async (target, ct) =>
            {
                (OutboxCycleResult result, long sourcePendingDepth) =
                    await ProcessSourceAsync(target, ct).ConfigureAwait(false);
                return (result.HasMoreEligibleWork, result.EarliestPendingOccurredOn, sourcePendingDepth);
            },
            (sourceName, ex) => LogSourceProcessingError(logger, sourceName, ex),
            cancellationToken).ConfigureAwait(false);

        // Publish what THIS instance observed this cycle. A source that threw contributes zero, so
        // an outage reads as a drop rather than as a stale plateau (see the gauge's remarks).
        OutboxMetrics.SetPendingDepth(pendingDepth);

        return new OutboxCycleResult(hasMoreEligibleWork, earliestPendingOccurredOn);
    }

    /// <summary>
    /// Drains one source and reports both its cycle result and the backlog it observed, so the
    /// caller can sum the depth across sources for the <c>outbox.pending.depth</c> gauge.
    /// </summary>
    private async Task<(OutboxCycleResult Cycle, long PendingDepth)> ProcessSourceAsync(
        TenantDataSourceTarget target,
        CancellationToken cancellationToken)
    {
        var source = target.Source;
        var sourceName = target.ToString();
        // The tenant is set before the context is asked for (see CreateTenantScope).
        using var scope = scopeFactory.CreateTenantScope(target);

        var dbContextFactory = scope.ServiceProvider.GetRequiredService<DbContexts.Factory.IDbContextFactory>();
        var context = dbContextFactory.GetDbContext(source);

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoff = now.Subtract(TimeSpan.FromSeconds(_settings.ProcessingDelaySeconds));

        var (messages, keyAware, pendingDepth) = await FetchWorkAsync(context, sourceName, now, cancellationToken)
            .ConfigureAwait(false);

        // Split the ordered batch: the eligible prefix is processed now; the pending remainder
        // only informs how long to wait before the next cycle.
        var eligibleCount = 0;
        while (eligibleCount < messages.Count && messages[eligibleCount].OccurredOn < cutoff)
        {
            eligibleCount++;
        }

        DateTime? earliestPending = eligibleCount < messages.Count ? messages[eligibleCount].OccurredOn : null;

        if (eligibleCount == 0)
        {
            return (new OutboxCycleResult(HasMoreEligibleWork: false, earliestPending), pendingDepth);
        }

        var lockToken = Guid.NewGuid();
        var leaseUntil = now.AddSeconds(_settings.LeaseSeconds);
        var (toProcess, deferredKeyMates) = await ClaimEligibleAsync(context, messages, eligibleCount, now, leaseUntil, lockToken, cancellationToken)
            .ConfigureAwait(false);

        if (toProcess.Count == 0)
        {
            // Another replica claimed the whole prefix between fetch and claim.
            return (new OutboxCycleResult(HasMoreEligibleWork: false, earliestPending), pendingDepth);
        }

        LogProcessingBatch(logger, toProcess.Count, sourceName);

        // Every outcome is persisted by DispatchMessagesAsync itself, through guarded set-based
        // updates (failures per row, deliveries per flush), so there is no batch save here: a
        // cancellation partway through still flushes the rows already delivered to the database
        // rather than leaving them only in the change tracker.
        var processedAny = await DispatchMessagesAsync(context, toProcess, target, lockToken, leaseUntil, cancellationToken)
            .ConfigureAwait(false);

        // A full eligible batch with progress means more eligible rows may be waiting, and so do
        // key-mates this cycle deferred behind their key's head row: once that row is delivered
        // they are claimable at once, and waiting out the polling interval (300s in deployed
        // environments) for each successor would serialize a key at one row per poll. The progress
        // requirement stops a fully-failing batch from hot-spinning the processor. A key-aware fetch
        // never returns the key-mates behind a head row, so there the table is asked instead.
        var hasMoreEligibleWork = processedAny
            && (eligibleCount == _settings.BatchSize
                || deferredKeyMates
                || keyAware && await HasPendingKeyMatesAsync(context, toProcess, cancellationToken).ConfigureAwait(false));

        return (new OutboxCycleResult(hasMoreEligibleWork, earliestPending), pendingDepth);
    }

    /// <summary>
    /// Builds the broker-publish circuit breaker from <see cref="BrokerResilienceDefaults"/>.
    /// <see cref="OperationCanceledException"/> is excluded from the handled set: a host shutdown
    /// cancelling a batch mid-flight is not evidence that the broker is unhealthy, and letting it
    /// count toward the failure ratio would leave the circuit open against a perfectly good broker
    /// on the next start. The breaker runs on the processor's clock, so a test driving the clock
    /// drives the break duration too.
    /// </summary>
    private static ResiliencePipeline BuildBrokerPublishPipeline(TimeProvider timeProvider) =>
        new ResiliencePipelineBuilder { TimeProvider = timeProvider }
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                FailureRatio = BrokerResilienceDefaults.FailureRatio,
                MinimumThroughput = BrokerResilienceDefaults.MinimumThroughput,
                SamplingDuration = BrokerResilienceDefaults.SamplingDuration,
                BreakDuration = BrokerResilienceDefaults.BreakDuration,
                ShouldHandle = new PredicateBuilder()
                    .Handle<Exception>(ex => ex is not OperationCanceledException),
            })
            .Build();

    /// <summary>
    /// One claimed batch's progress through <see cref="DispatchMessagesAsync"/>: the claimed rows in
    /// dispatch order, the lock token every renewal and stamp is guarded by, this replica's current
    /// lease expiry, the delivered rows awaiting their batched stamp, and the rows a renewal found
    /// under another token.
    /// </summary>
    private sealed class ClaimedBatch(List<OutboxMessage> messages, Guid lockToken, DateTime leaseUntil)
    {
        public List<OutboxMessage> Messages { get; } = messages;

        public Guid LockToken { get; } = lockToken;

        public DateTime LeaseUntil { get; set; } = leaseUntil;

        public List<OutboxMessage> PendingStamps { get; } = [];

        public HashSet<Guid> LostIds { get; } = [];
    }
}
