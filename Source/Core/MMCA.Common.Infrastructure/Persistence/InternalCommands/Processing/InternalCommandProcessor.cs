using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Diagnostics;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Administration;
using MMCA.Common.Infrastructure.Persistence.Polling;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <summary>
/// Background service that drains the <c>InternalCommands</c> tables this host owns: it claims due
/// rows with a lease, executes each one through the ordinary CQRS pipeline in a fresh DI scope, and
/// records the outcome.
/// <para>
/// Every relational physical data source in use by this host has its own <c>InternalCommands</c>
/// table and each cycle drains them all, so a service only ever runs the work queued in its own
/// databases. The claim lease is what makes scale-out safe: two replicas racing for a row both issue
/// the same conditional update and exactly one matches.
/// </para>
/// <para>
/// Execution is at-least-once. A replica that dies after its handler committed and before the row
/// was stamped releases the row when its lease expires, and the command runs again. Handlers must be
/// idempotent, which is the same contract the outbox already places on event handlers.
/// </para>
/// </summary>
/// <param name="scopeFactory">Factory for the per-cycle scope and the fresh per-execution scope.</param>
/// <param name="logger">Logger for processing diagnostics.</param>
/// <param name="options">Configurable queue settings.</param>
/// <param name="signal">Signal to wait on between cycles for immediate wake-up.</param>
/// <param name="tableTargets">Decides which databases (and per-tenant copies) hold a queue table this host drains.</param>
/// <param name="timeProvider">Clock abstraction for the startup delay and every lease, backoff and
/// eligibility timestamp; injected so tests can drive the loop deterministically.</param>
public sealed partial class InternalCommandProcessor(
    IServiceScopeFactory scopeFactory,
    ILogger<InternalCommandProcessor> logger,
    IOptions<InternalCommandsSettings> options,
    IInternalCommandSignal signal,
    FrameworkTableTargets tableTargets,
    TimeProvider timeProvider) : BackgroundService
{
    /// <summary>
    /// Name of the per-cycle poll activity wrapping the queue fetch. Must stay in sync with
    /// <c>OutboxPollFilterProcessor</c> in MMCA.Common.Aspire, which suppresses these spans and their
    /// SqlClient children from telemetry export (Aspire has no project references, so the string is
    /// deliberately duplicated there).
    /// </summary>
    internal const string PollActivityName = "InternalCommandPoll";

    /// <summary>Column width of <c>LastError</c>; a longer message is truncated to fit.</summary>
    internal const int MaxErrorLength = 4000;

    /// <summary>
    /// Authentication type stamped on the identity rebuilt from a row. It is what makes
    /// <c>IsAuthenticated</c> true, and it names the hop the identity came back from.
    /// </summary>
    internal const string PrincipalAuthenticationType = "InternalCommand";

    private static readonly ActivitySource InternalCommandActivitySource = new(InternalCommandMetrics.MeterName);

    /// <summary>The queue settings this loop runs with; a dedicated lane reads the same values.</summary>
    internal InternalCommandsSettings Settings { get; } = options.Value;
    private readonly TimeProvider _timeProvider = timeProvider;

    /// <summary>
    /// The command type a registered dedicated lane owns, which the fetch and the count exclude; null
    /// when no lane is registered. Resolved once, on the first cycle (see <see cref="GetExcludedCommandType"/>).
    /// </summary>
    private string? _excludedCommandType;

    /// <summary>Whether <see cref="_excludedCommandType"/> has been resolved.</summary>
    private bool _exclusionResolved;

    /// <inheritdoc />
    /// <remarks>The loop, startup delay and smart wait are the shared <see cref="PollingLoop"/>.</remarks>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        PollingLoop.RunAsync(
            _timeProvider,
            () => GetTargets().Count > 0,
            () => LogNoRelationalSources(logger),
            async ct =>
            {
                var cycle = await ProcessDueCommandsAsync(ct).ConfigureAwait(false);
                return (cycle.HasMoreDueWork, cycle.EarliestUpcoming);
            },
            ex => LogCycleError(logger, ex),
            Settings.ProcessingDelaySeconds,
            Settings.PollingIntervalSeconds,
            signal.WaitAsync,
            stoppingToken);

    /// <summary>
    /// The units this cycle visits: every relational source this host owns (every source backing a
    /// registered entity plus the configured scheduling target; Cosmos has no queue table) against
    /// the shared database, plus one extra unit per tenant that keeps its own copy of a source, whose
    /// queue table nothing else opens.
    /// </summary>
    internal IReadOnlyList<TenantDataSourceTarget> GetTargets() =>
        tableTargets.Relational(Settings.DataSource, Settings.DatabaseName);

    /// <summary>
    /// Drains every target once and aggregates the per-source results: any source with more due work
    /// triggers an immediate re-poll, the earliest upcoming instant across all sources drives the
    /// smart wait, and the backlog observed across all sources feeds the depth gauge.
    /// </summary>
    /// <param name="cancellationToken">Cancels the cycle.</param>
    /// <returns>The aggregated cycle result.</returns>
    /// <remarks>Internal so tests can drive one cycle without advancing the loop's timers.</remarks>
    internal async Task<InternalCommandCycleResult> ProcessDueCommandsAsync(CancellationToken cancellationToken)
    {
        await SignLegacyRowsOnceAsync(cancellationToken).ConfigureAwait(false);
        var (hasMoreDueWork, earliestUpcoming, pendingDepth) = await PollingLoop.DrainAllAsync(
            GetTargets(),
            async (target, ct) =>
            {
                (InternalCommandCycleResult result, long sourceDepth) =
                    await ProcessSourceAsync(target, ct).ConfigureAwait(false);
                return (result.HasMoreDueWork, result.EarliestUpcoming, sourceDepth);
            },
            (sourceName, ex) => LogSourceError(logger, sourceName, ex),
            cancellationToken).ConfigureAwait(false);

        InternalCommandMetrics.SetPendingDepth(pendingDepth);

        return new InternalCommandCycleResult(hasMoreDueWork, earliestUpcoming);
    }

    /// <summary>
    /// Drains one target and reports both its cycle result and the backlog it observed, so the caller
    /// can sum the depth across sources for the gauge.
    /// </summary>
    private async Task<(InternalCommandCycleResult Cycle, long PendingDepth)> ProcessSourceAsync(
        TenantDataSourceTarget target,
        CancellationToken cancellationToken)
    {
        var sourceName = target.ToString();
        // The tenant is set before the context is asked for (see CreateTenantScope).
        using var scope = scopeFactory.CreateTenantScope(target);

        var context = scope.ServiceProvider.GetRequiredService<IDbContextFactory>().GetDbContext(target.Source);

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoff = now.Subtract(TimeSpan.FromSeconds(Settings.ProcessingDelaySeconds));

        var candidates = await FetchCandidatesAsync(context, sourceName, now, cancellationToken).ConfigureAwait(false);
        var pendingDepth = await CountPendingAsync(context, sourceName, candidates.Count, now, cancellationToken)
            .ConfigureAwait(false);

        // The fetch is ordered by ScheduledOn over exactly the pending predicate, so its first row IS
        // the oldest: the gauge costs no extra query, only a subtraction, and a row still in the
        // future reports zero because it is not yet late.
        InternalCommandMetrics.SetOldestDueAge(
            sourceName,
            candidates.Count == 0 ? 0 : Math.Max((now - candidates[0].ScheduledOn).TotalSeconds, 0));

        // Split the ordered batch: the due prefix runs now, the remainder only informs the wait.
        var dueCount = 0;
        while (dueCount < candidates.Count && candidates[dueCount].ScheduledOn <= cutoff)
        {
            dueCount++;
        }

        DateTime? earliestUpcoming = dueCount < candidates.Count ? candidates[dueCount].ScheduledOn : null;

        if (dueCount == 0)
        {
            return (new InternalCommandCycleResult(HasMoreDueWork: false, earliestUpcoming), pendingDepth);
        }

        var claimToken = Guid.NewGuid();
        var claimed = await ClaimDueAsync(context, candidates, dueCount, now, claimToken, cancellationToken)
            .ConfigureAwait(false);

        if (claimed.Count == 0)
        {
            // Another replica claimed the whole prefix between the fetch and the claim.
            return (new InternalCommandCycleResult(HasMoreDueWork: false, earliestUpcoming), pendingDepth);
        }

        LogClaimedBatch(logger, claimed.Count, sourceName);

        var progressed = false;
        foreach (var row in claimed)
        {
            // The claim lease covers the whole batch, so a slow batch can outlive it and let another
            // replica start a later row while this one is still busy. Renewing the lease row by row,
            // and confirming the claim is still ours in the same guarded statement, makes the lease
            // cover one handler at a time (which is how LeaseSeconds is documented).
            if (!await RenewClaimAsync(context, row, claimToken, cancellationToken).ConfigureAwait(false))
            {
                LogLeaseLostBeforeExecution(logger, row.Id);
                continue;
            }

            progressed |= await ExecuteClaimedAsync(context, row, sourceName, claimToken, cancellationToken)
                .ConfigureAwait(false);
        }

        return (
            new InternalCommandCycleResult(
                HasMoreDueWork: dueCount == Settings.BatchSize && progressed,
                earliestUpcoming),
            pendingDepth);
    }

    /// <summary>
    /// Fetches the oldest runnable rows for one source. The query runs inside its own activity
    /// (explicit using block) so <c>OutboxPollFilterProcessor</c> can suppress it and its SqlClient
    /// child span from export: an idle fleet polling around the clock would otherwise dominate
    /// telemetry ingestion. No <c>ScheduledOn</c> cutoff in SQL, so the caller can smart-wait until
    /// the earliest upcoming row becomes due; ordering by <c>ScheduledOn</c> guarantees due rows sort
    /// before upcoming ones. Rows under another replica's unexpired lease are skipped entirely.
    /// </summary>
    private async Task<List<InternalCommandMessage>> FetchCandidatesAsync(
        ApplicationDbContext context,
        string sourceName,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var excluded = GetExcludedCommandType();

        using var pollActivity = InternalCommandActivitySource.StartActivity(PollActivityName);
        pollActivity?.SetTag("messaging.internal_commands.data_source", sourceName);

        var pending = context.Set<InternalCommandMessage>().AsNoTracking()
            .Where(c => c.ProcessedOn == null
                && c.DeadLetteredOn == null
                && (c.ClaimedUntil == null || c.ClaimedUntil < now));

        if (excluded is not null)
        {
            pending = pending.Where(c => c.CommandType != excluded);
        }

        return await pending
            .OrderBy(c => c.ScheduledOn)
            .ThenBy(c => c.Id)
            .Take(Settings.BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Backlog depth for one source, derived from the fetch wherever it can be: a batch that came
    /// back short IS the whole backlog, so the steady state costs nothing extra. Only a saturated
    /// batch (exactly the state an operator alerts on) pays for a COUNT, inside the same suppressed
    /// poll activity.
    /// </summary>
    private async Task<long> CountPendingAsync(
        ApplicationDbContext context,
        string sourceName,
        int fetchedCount,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (fetchedCount < Settings.BatchSize)
        {
            return fetchedCount;
        }

        var excluded = GetExcludedCommandType();

        using var pollActivity = InternalCommandActivitySource.StartActivity(PollActivityName);
        pollActivity?.SetTag("messaging.internal_commands.data_source", sourceName);

        var pending = context.Set<InternalCommandMessage>()
            .Where(c => c.ProcessedOn == null
                && c.DeadLetteredOn == null
                && (c.ClaimedUntil == null || c.ClaimedUntil < now));

        if (excluded is not null)
        {
            pending = pending.Where(c => c.CommandType != excluded);
        }

        return await pending
            .LongCountAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The command type a dedicated lane drains instead of this loop, or null when no lane is
    /// registered (the default, under which the fetch and the count are exactly the pending
    /// predicate). Read once, on the first cycle, from a scope, so a lane registered before or after
    /// this processor is seen either way.
    /// </summary>
    private string? GetExcludedCommandType()
    {
        if (!_exclusionResolved)
        {
            using var scope = scopeFactory.CreateScope();
            _excludedCommandType = scope.ServiceProvider.GetService<InternalCommandLanes>()?.DedicatedCommandType;
            _exclusionResolved = true;
        }

        return _excludedCommandType;
    }

    /// <summary>
    /// Claims the due prefix of the fetched batch with a lease before executing anything: a
    /// concurrent replica's claim update wins or loses per row atomically, so two replicas can never
    /// run the same command at the same time. Returns the rows this replica actually owns (empty when
    /// another replica claimed the whole prefix between the fetch and the claim).
    /// </summary>
    internal async Task<List<InternalCommandMessage>> ClaimDueAsync(
        ApplicationDbContext context,
        List<InternalCommandMessage> candidates,
        int dueCount,
        DateTime now,
        Guid claimToken,
        CancellationToken cancellationToken)
    {
        Guid[] dueIds = [.. candidates.Take(dueCount).Select(c => c.Id)];
        var leaseUntil = now.AddSeconds(Settings.LeaseSeconds);
        var queue = context.Set<InternalCommandMessage>();

        var claimedCount = await queue
            .Where(c => dueIds.Contains(c.Id)
                && c.ProcessedOn == null
                && c.DeadLetteredOn == null
                && (c.ClaimedUntil == null || c.ClaimedUntil < now))
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.ClaimedUntil, leaseUntil).SetProperty(c => c.ClaimedBy, claimToken),
                cancellationToken)
            .ConfigureAwait(false);

        if (claimedCount == 0)
        {
            return [];
        }

        if (claimedCount == dueIds.Length)
        {
            return [.. candidates.Take(dueCount)];
        }

        // Partial claim: run only the rows carrying this replica's token.
        var claimedIds = await queue.AsNoTracking()
            .Where(c => dueIds.Contains(c.Id) && c.ClaimedBy == claimToken)
            .Select(c => c.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var claimedSet = claimedIds.ToHashSet();
        return [.. candidates.Take(dueCount).Where(c => claimedSet.Contains(c.Id))];
    }

    /// <summary>
    /// Renews this replica's lease on one claimed row just before it runs, in a statement guarded on
    /// the claim token, so a row another replica has taken over since the batch claim is skipped
    /// rather than run a second time. Returns whether the claim is still this replica's.
    /// </summary>
    internal async Task<bool> RenewClaimAsync(
        ApplicationDbContext context,
        InternalCommandMessage row,
        Guid claimToken,
        CancellationToken cancellationToken)
    {
        var leaseUntil = _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(Settings.LeaseSeconds);

        var kept = await context.Set<InternalCommandMessage>()
            .Where(c => c.Id == row.Id && c.ClaimedBy == claimToken)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ClaimedUntil, leaseUntil), cancellationToken)
            .ConfigureAwait(false);

        return kept > 0;
    }

    /// <summary>
    /// Runs one claimed row and records its outcome. Returns whether the row reached a terminal state
    /// this cycle (completed or dead-lettered), which is what tells the caller a full batch made
    /// progress and is worth re-polling for.
    /// </summary>
    /// <remarks>
    /// The optional observer is invoked just before a failed attempt is recorded (a <c>Result.Failure</c>
    /// or an exception, whether the row then retries or dead-letters). The shared loop passes none; a
    /// dedicated lane uses it to cool a failing receiver down.
    /// </remarks>
    internal async Task<bool> ExecuteClaimedAsync(
        ApplicationDbContext context,
        InternalCommandMessage row,
        string sourceName,
        Guid claimToken,
        CancellationToken cancellationToken,
        Action? onFailedAttempt = null)
    {
        using var activity = StartExecutionActivity(row, sourceName);

        IInternalCommand? command;
        try
        {
            command = row.DeserializeCommand();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // A payload that no longer fits the type is terminal for the same reason an unresolvable
            // type is: retrying cannot change the stored bytes. Letting the exception escape would strand
            // the rest of the claimed batch under this replica's lease and would never dead-letter the row.
            await DeadLetterAsync(context, row, claimToken, $"Payload cannot be deserialized as {row.CommandType}: {ex.Message}", "payload_invalid", cancellationToken)
                .ConfigureAwait(false);
            LogPayloadInvalid(logger, row.Id, row.CommandType, ex);
            return true;
        }

        if (command is null)
        {
            // Terminal on the first attempt, unlike the outbox: an outbox row's type may simply live
            // in an assembly that has not loaded yet, while a queue row can only be executed by a
            // handler this host registers, and a host that cannot even name the command type has no
            // such handler. Retrying would burn the attempt budget waiting for a fact that will not
            // change.
            await DeadLetterAsync(context, row, claimToken, $"Cannot resolve command type: {row.CommandType}", "type_unresolvable", cancellationToken)
                .ConfigureAwait(false);
            LogTypeUnresolvable(logger, row.Id, row.CommandType);
            return true;
        }

        var startedOn = _timeProvider.GetUtcNow().UtcDateTime;
        var commandTypeTag = new KeyValuePair<string, object?>("command_type", row.CommandType);
        InternalCommandMetrics.LagHistogram.Record(
            Math.Max((startedOn - row.ScheduledOn).TotalSeconds, 0),
            commandTypeTag);

        var startTimestamp = _timeProvider.GetTimestamp();
        (Result? result, Exception? failure) = await InvokeAsync(row, command, cancellationToken).ConfigureAwait(false);
        InternalCommandMetrics.DurationHistogram.Record(
            _timeProvider.GetElapsedTime(startTimestamp).TotalSeconds,
            commandTypeTag);

        if (result is null && failure is null)
        {
            // No handler registered in this host. A deployment fact, not a transient failure, so it
            // is terminal for the same reason an unresolvable type is.
            await DeadLetterAsync(context, row, claimToken, $"No command handler is registered for {row.CommandType}", "handler_missing", cancellationToken, command)
                .ConfigureAwait(false);
            LogHandlerMissing(logger, row.Id, row.CommandType);
            return true;
        }

        if (failure is null && result is { IsSuccess: true })
        {
            await CompleteAsync(context, row, claimToken, cancellationToken).ConfigureAwait(false);
            InternalCommandMetrics.ProcessedCounter.Add(1, commandTypeTag);
            LogCompleted(logger, row.Id, row.CommandType);
            return true;
        }

        onFailedAttempt?.Invoke();
        return await RecordFailedAttemptAsync(
            context, row, claimToken, result, failure, commandTypeTag, activity, cancellationToken, command)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Records one failed attempt: either a retry with backoff, or a dead letter when the attempt
    /// budget is spent. A <c>Result.Failure</c> and a thrown exception are the same operational fact
    /// here (the work did not happen), so both consume an attempt and both are recorded verbatim;
    /// the difference an operator cares about is WHY, not which mechanism reported it.
    /// </summary>
    /// <returns><see langword="true"/> when the row was dead-lettered, false when it will retry.</returns>
    /// <remarks>
    /// <paramref name="command"/> is the deserialized command when the caller has it; a caller that
    /// charges an attempt without executing (a cooling lane) passes none, and a dead letter then
    /// deserializes the row for its callbacks.
    /// </remarks>
    internal async Task<bool> RecordFailedAttemptAsync(
        ApplicationDbContext context,
        InternalCommandMessage row,
        Guid claimToken,
        Result? result,
        Exception? failure,
        KeyValuePair<string, object?> commandTypeTag,
        Activity? activity,
        CancellationToken cancellationToken,
        IInternalCommand? command = null)
    {
        var reason = failure is null ? "result_failure" : "exception";
        var message = failure is null ? DescribeErrors(result!) : ExceptionChain.Describe(failure);
        activity?.SetStatus(ActivityStatusCode.Error, message);
        InternalCommandMetrics.FailedCounter.Add(1, commandTypeTag, new KeyValuePair<string, object?>("reason", reason));

        var attempts = row.Attempts + 1;

        // The stack goes on its own Warning line, once per throwing attempt. The retry and dead-letter
        // lines below deliberately carry no exception: one attached would move them from AppTraces to
        // AppExceptions, where a dead-letter alert reading AppTraces would never see them.
        if (failure is not null)
        {
            LogAttemptThrew(logger, row.Id, row.CommandType, attempts, failure);
        }
        if (attempts >= Settings.MaxAttempts)
        {
            await DeadLetterAsync(context, row, claimToken, message, "attempts_exhausted", cancellationToken, command)
                .ConfigureAwait(false);
            LogAttemptsExhausted(logger, row.Id, row.CommandType, attempts, message);
            return true;
        }

        await ScheduleRetryAsync(context, row, claimToken, attempts, message, cancellationToken).ConfigureAwait(false);
        LogAttemptFailed(logger, row.Id, row.CommandType, attempts, message);
        return false;
    }

    /// <summary>
    /// Executes one command in a FRESH DI scope, with the scheduling principal and tenant restored,
    /// so it runs exactly as a request would: the same decorators, the same unit of work, the same
    /// authorization answer, the same audit stamps.
    /// </summary>
    /// <returns>
    /// The handler's result and no exception on a completed call; a null result and no exception when
    /// no handler is registered; a null result and the exception when the call threw.
    /// </returns>
    private async Task<(Result? Result, Exception? Failure)> InvokeAsync(
        InternalCommandMessage row,
        IInternalCommand command,
        CancellationToken cancellationToken)
    {
        using var executionScope = scopeFactory.CreateScope();

        // One shared, signature-checked restore for every background hop (see AmbientOrigin): tenant first
        // (it routes the context factory and every query filter), then the principal, then the correlation id.
        using var origin = AmbientOrigin.RestoreRow(
            executionScope.ServiceProvider, Messaging.OriginSigning.OriginHop.InternalCommand, row.Id, row.CommandType, row.Payload,
            row.UserId,
            row.UserRoles,
            row.UserPermissions,
            row.TenantId,
            row.CorrelationId,
            PrincipalAuthenticationType);

        // Marks the flow as the durable path, so a handler shared with an inline endpoint can report a
        // transient failure here (and get the row retried) where the endpoint would swallow it.
        using var execution = InternalCommandExecution.Begin();

        try
        {
            var result = await InternalCommandDispatcher
                .ExecuteAsync(executionScope.ServiceProvider, command, cancellationToken)
                .ConfigureAwait(false);

            return (result, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown, not a command failure. Leave the row leased: it becomes claimable again
            // when the lease expires and the command is retried then, rather than being charged an
            // attempt for work the host never let finish.
            throw;
        }
#pragma warning disable CA1031 // Any handler exception is the row's failed outcome, recorded and retried by the processor
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return (null, ex);
        }
    }

    /// <summary>Stamps a completed row, guarded by this replica's claim token.</summary>
    private Task<bool> CompleteAsync(
        ApplicationDbContext context,
        InternalCommandMessage row,
        Guid claimToken,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var attempts = row.Attempts + 1;

        return StampAsync(
            context,
            row.Id,
            claimToken,
            guarded => guarded.ExecuteUpdateAsync(
                s => s.SetProperty(c => c.ProcessedOn, now)
                      .SetProperty(c => c.Attempts, attempts)
                      .SetProperty(c => c.LastError, (string?)null)
                      .SetProperty(c => c.ClaimedUntil, (DateTime?)null)
                      .SetProperty(c => c.ClaimedBy, (Guid?)null),
                cancellationToken));
    }

    /// <summary>
    /// Re-leases a failed row for its backoff instead of releasing it. The claim is not cleared
    /// outright because the poll skips leased rows: parking the row under its own lease is what turns
    /// the backoff into an actual wait rather than an immediate re-attempt on the next signal.
    /// </summary>
    private Task<bool> ScheduleRetryAsync(
        ApplicationDbContext context,
        InternalCommandMessage row,
        Guid claimToken,
        int attempts,
        string message,
        CancellationToken cancellationToken)
    {
        var retryAt = _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(ComputeRetryBackoffSeconds(attempts));
        var truncated = ColumnWidth.Truncate(message, MaxErrorLength);

        return StampAsync(
            context,
            row.Id,
            claimToken,
            guarded => guarded.ExecuteUpdateAsync(
                s => s.SetProperty(c => c.Attempts, attempts)
                      .SetProperty(c => c.LastError, truncated)
                      .SetProperty(c => c.ClaimedUntil, (DateTime?)retryAt),
                cancellationToken));
    }

    /// <summary>
    /// Abandons a row, recording why, and releases its lease so nothing re-claims it. When the stamp
    /// matched (this replica still held the claim), runs the command type's dead-letter callbacks.
    /// </summary>
    /// <remarks>
    /// The deserialized command is passed when the caller has it; otherwise the row is deserialized
    /// for the callbacks, and a row that cannot be has none to run.
    /// </remarks>
    private async Task DeadLetterAsync(
        ApplicationDbContext context,
        InternalCommandMessage row,
        Guid claimToken,
        string message,
        string reason,
        CancellationToken cancellationToken,
        IInternalCommand? command = null)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var attempts = row.Attempts + 1;
        var truncated = ColumnWidth.Truncate(message, MaxErrorLength);

        var stamped = await StampAsync(
            context,
            row.Id,
            claimToken,
            guarded => guarded.ExecuteUpdateAsync(
                s => s.SetProperty(c => c.Attempts, attempts)
                      .SetProperty(c => c.LastError, truncated)
                      .SetProperty(c => c.DeadLetteredOn, (DateTime?)now)
                      .SetProperty(c => c.ClaimedUntil, (DateTime?)null)
                      .SetProperty(c => c.ClaimedBy, (Guid?)null),
                cancellationToken)).ConfigureAwait(false);

        InternalCommandMetrics.DeadLetterCounter.Add(
            1,
            new KeyValuePair<string, object?>("command_type", row.CommandType),
            new KeyValuePair<string, object?>("reason", reason));

        if (stamped && (command ?? TryDeserialize(row)) is { } deadCommand)
        {
            await NotifyDeadLetterAsync(row, deadCommand, new InternalCommandDeadLetterNotice(row.Id, reason, truncated ?? message, attempts), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The row's command, or <see langword="null"/> when its type or payload cannot be read.</summary>
    private static IInternalCommand? TryDeserialize(InternalCommandMessage row)
    {
        try
        {
            return row.DeserializeCommand();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs the dead-letter callbacks (<see cref="IInternalCommandDeadLetterHandler{TCommand}"/>) in a
    /// fresh scope with the row's origin restored, as the command itself ran. Best-effort: the row is
    /// already dead-lettered, so a failing callback is logged and not retried.
    /// </summary>
    private async Task NotifyDeadLetterAsync(
        InternalCommandMessage row,
        IInternalCommand command,
        InternalCommandDeadLetterNotice notice,
        CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        using var origin = AmbientOrigin.RestoreRow(
            scope.ServiceProvider, Messaging.OriginSigning.OriginHop.InternalCommand, row.Id, row.CommandType, row.Payload,
            row.UserId,
            row.UserRoles,
            row.UserPermissions,
            row.TenantId,
            row.CorrelationId,
            PrincipalAuthenticationType);

        try
        {
            await InternalCommandDispatcher
                .NotifyDeadLetterAsync(scope.ServiceProvider, command, notice, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Best-effort callback after the row is already dead-lettered; the failure is logged, never retried
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogDeadLetterCallbackFailed(logger, row.Id, row.CommandType, ex);
        }
    }

    /// <summary>
    /// Writes one outcome as a set-based update guarded by the claim token: a replica whose lease
    /// expired mid-execution matches nothing here and silently drops its stale outcome rather than
    /// overwriting the record of the replica that has since taken the row.
    /// </summary>
    /// <param name="context">The poll context holding the row.</param>
    /// <param name="id">The row to stamp.</param>
    /// <param name="claimToken">This replica's claim token, which the update is guarded by.</param>
    /// <param name="update">
    /// Applies the outcome to the guarded query. Taken as a delegate over the QUERY rather than as an
    /// expression over EF's setter builder, so the callers below read as ordinary
    /// <c>ExecuteUpdateAsync</c> calls and this method owns only the guard and the lost-lease log.
    /// </param>
    /// <returns><see langword="true"/> when the row was stamped; false when the lease was lost.</returns>
    private async Task<bool> StampAsync(
        ApplicationDbContext context,
        Guid id,
        Guid claimToken,
        Func<IQueryable<InternalCommandMessage>, Task<int>> update)
    {
        var guarded = context.Set<InternalCommandMessage>()
            .Where(c => c.Id == id && c.ClaimedBy == claimToken);

        var stamped = await update(guarded).ConfigureAwait(false);

        if (stamped == 0)
        {
            LogLeaseLost(logger, id);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Exponential backoff for a failed command: <c>base * 2^(attempts - 1)</c>, multiplied by a
    /// random jitter factor in <c>[0.8, 1.2]</c> and then capped at
    /// <c>InternalCommands:MaxRetryBackoffSeconds</c>. The jitter is what keeps a batch that failed
    /// together (one dependency outage fails every row in the same instant) from retrying in lockstep
    /// and re-hammering that dependency on a single shared schedule.
    /// </summary>
    /// <param name="attempts">The attempt number that just failed, counting from one.</param>
    /// <returns>The wait, in seconds, before the row becomes claimable again.</returns>
    internal double ComputeRetryBackoffSeconds(int attempts) =>
        PollingLoop.ComputeRetryBackoffSeconds(attempts, Settings.RetryBackoffBaseSeconds, Settings.MaxRetryBackoffSeconds);

    /// <summary>
    /// Renders a failed result's errors for the <c>LastError</c> column. Codes and messages only: the
    /// column is read by an operator deciding whether to requeue, and the payload that produced them
    /// is deliberately not projected anywhere (ADR-005).
    /// </summary>
    private static string DescribeErrors(Result result) =>
        result.Errors.Count == 0
            ? "The handler returned a failure with no errors."
            : string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Message}"));

    /// <summary>
    /// Starts an activity linked to the trace context captured at schedule time, so the deferred
    /// execution appears under the request that asked for it. Returns null when no trace context was
    /// captured (a row scheduled outside any activity).
    /// <para>
    /// The parent carries the STORED trace flags (null reads as <see cref="ActivityTraceFlags.None"/>)
    /// and is marked remote, so a parent-based sampler records the execution span exactly when the
    /// scheduling request was sampled, as the outbox processor does.
    /// </para>
    /// </summary>
    internal static Activity? StartExecutionActivity(InternalCommandMessage row, string sourceName)
    {
        if (string.IsNullOrEmpty(row.TraceId) || string.IsNullOrEmpty(row.SpanId))
        {
            return null;
        }

        var parentContext = new ActivityContext(
            ActivityTraceId.CreateFromString(row.TraceId),
            ActivitySpanId.CreateFromString(row.SpanId),
            (ActivityTraceFlags)(row.TraceFlags ?? 0),
            isRemote: true);

        var activity = InternalCommandActivitySource.StartActivity(
            "InternalCommandExecute",
            ActivityKind.Consumer,
            parentContext);

        activity?.SetTag("messaging.internal_commands.command_id", row.Id.ToString());
        activity?.SetTag("messaging.internal_commands.command_type", row.CommandType);
        activity?.SetTag("messaging.internal_commands.data_source", sourceName);

        return activity;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal command processor idle: no relational data sources in use (Cosmos DB does not support the queue table)")]
    private static partial void LogNoRelationalSources(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Internal command cycle failed")]
    private static partial void LogCycleError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Internal command processing failed for data source {DataSourceName}")]
    private static partial void LogSourceError(ILogger logger, string dataSourceName, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Claimed {Count} due internal commands from {DataSourceName}")]
    private static partial void LogClaimedBatch(ILogger logger, int count, string dataSourceName);

    // Debug, not Information: this fires once per executed command and would otherwise be the single
    // noisiest line in steady state, a real telemetry-ingestion cost (rubric section 31, the
    // published COST guide). Failures stay loud.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Internal command {CommandId} ({CommandType}) completed")]
    private static partial void LogCompleted(ILogger logger, Guid commandId, string commandType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal command {CommandId} ({CommandType}) failed on attempt {Attempts} and will be retried: {Error}")]
    private static partial void LogAttemptFailed(ILogger logger, Guid commandId, string commandType, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal command {CommandId} ({CommandType}) attempt {Attempts} threw")]
    private static partial void LogAttemptThrew(ILogger logger, Guid commandId, string commandType, int attempts, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Internal command {CommandId} ({CommandType}) dead-lettered after {Attempts} attempts: {Error}")]
    private static partial void LogAttemptsExhausted(ILogger logger, Guid commandId, string commandType, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Internal command {CommandId} dead-lettered: command type not resolvable, {CommandType}. Give the command an [InternalCommandName] so its rows carry an identity a rename, namespace move, or assembly move cannot break")]
    private static partial void LogTypeUnresolvable(ILogger logger, Guid commandId, string commandType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Internal command {CommandId} dead-lettered: this host registers no ICommandHandler for {CommandType}. Either the owning module is disabled here, or the row belongs to another service's queue")]
    private static partial void LogHandlerMissing(ILogger logger, Guid commandId, string commandType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal command {CommandId} dead-lettered: its payload cannot be deserialized as {CommandType}")]
    private static partial void LogPayloadInvalid(ILogger logger, Guid commandId, string commandType, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal command {CommandId} was skipped: another replica took over its claim before it ran")]
    private static partial void LogLeaseLostBeforeExecution(ILogger logger, Guid commandId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal command {CommandId} outlived its claim lease; its outcome was discarded because another replica now owns the row")]
    private static partial void LogLeaseLost(ILogger logger, Guid commandId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal command {CommandId} ({CommandType}) was dead-lettered, but a dead-letter callback failed; the row stays dead-lettered and the callback is not retried")]
    private static partial void LogDeadLetterCallbackFailed(ILogger logger, Guid commandId, string commandType, Exception exception);
}
