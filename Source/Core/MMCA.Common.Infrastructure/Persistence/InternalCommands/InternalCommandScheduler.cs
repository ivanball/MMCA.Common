using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Administration;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands;

/// <summary>
/// EF-backed <see cref="IInternalCommandScheduler"/>. Writes one row to the
/// <c>InternalCommands</c> table of the source named by
/// <see cref="InternalCommandsSettings.DataSource"/> and
/// <see cref="InternalCommandsSettings.DatabaseName"/>, on the SAME scoped
/// <see cref="IDbContextFactory"/> the calling handler's repositories use.
/// <para>
/// That shared context is the whole atomicity story. Inside an <c>ITransactional</c> command the
/// factory has already begun a transaction on every context it hands out (and enlists any it creates
/// later), so the row commits with the aggregate change or rolls back with it, and the processor is
/// signalled once after that commit succeeds (never on rollback). Outside a transaction there is
/// nothing to wait for, so the row is saved immediately and the processor is signalled.
/// </para>
/// </summary>
/// <param name="dbContextFactory">Scoped factory whose context the row is written on.</param>
/// <param name="tableTargets">Names the database a row is written to: the configured scheduling
/// target, or the database of the entity an owner-routed schedule names.</param>
/// <param name="options">Bound queue settings naming the target source.</param>
/// <param name="originCapture">Snapshots the scheduling user, tenant and correlation onto the row.</param>
/// <param name="signal">Wakes the processor when a row was saved outright, or after the commit of
/// the transaction it was enrolled in.</param>
/// <param name="logger">Logger for scheduling diagnostics.</param>
/// <param name="timeProvider">Clock stamping <c>CreatedOn</c> and resolving a relative delay;
/// injected so tests can schedule deterministically.</param>
internal sealed partial class InternalCommandScheduler(
    IDbContextFactory dbContextFactory,
    FrameworkTableTargets tableTargets,
    IOptions<InternalCommandsSettings> options,
    InternalCommandOriginCapture originCapture,
    IInternalCommandSignal signal,
    ILogger<InternalCommandScheduler> logger,
    TimeProvider timeProvider) : IInternalCommandScheduler
{
    /// <summary>
    /// Column width of <c>UserRoles</c>; a longer list keeps only the whole roles that fit. Shared with the outbox's
    /// column of the same name through <see cref="AmbientOrigin.MaxRolesLength"/>, so the two hops
    /// cannot disagree about what fits.
    /// </summary>
    internal const int MaxRolesLength = AmbientOrigin.MaxRolesLength;

    private static readonly Error NullCommandError =
        Error.Validation("InternalCommands.NullCommand", "A null command cannot be scheduled.");

    private readonly InternalCommandsSettings _settings = options.Value;
    private readonly TimeProvider _timeProvider = timeProvider;

    /// <inheritdoc />
    public Task<Result<Guid>> ScheduleAsync(
        IInternalCommand command,
        TimeSpan delay,
        CancellationToken cancellationToken = default) =>
        ScheduleAsync(
            command,
            delay > TimeSpan.Zero ? _timeProvider.GetUtcNow() + delay : null,
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<Guid>> ScheduleAsync(
        IInternalCommand command,
        DateTimeOffset? runAt = null,
        CancellationToken cancellationToken = default) =>
        ScheduleCoreAsync(command, runAt, owner: null, cancellationToken);

    /// <inheritdoc />
    public Task<Result<Guid>> ScheduleForAsync<TOwner>(
        IInternalCommand command,
        TimeSpan delay,
        CancellationToken cancellationToken)
        where TOwner : class =>
        ScheduleCoreAsync(
            command,
            delay > TimeSpan.Zero ? _timeProvider.GetUtcNow() + delay : null,
            typeof(TOwner),
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<Guid>> ScheduleForAsync<TOwner>(
        IInternalCommand command,
        DateTimeOffset? runAt,
        CancellationToken cancellationToken)
        where TOwner : class =>
        ScheduleCoreAsync(command, runAt, typeof(TOwner), cancellationToken);

    private async Task<Result<Guid>> ScheduleCoreAsync(
        IInternalCommand command,
        DateTimeOffset? runAt,
        Type? owner,
        CancellationToken cancellationToken)
    {
        if (command is null)
        {
            return Result.Failure<Guid>(NullCommandError);
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // A past instant is normalized to "now" rather than rejected: a caller computing a deadline
        // that has already slipped wants the work done immediately, not an error to handle.
        var scheduledOn = runAt is { } at && at.UtcDateTime > now ? at.UtcDateTime : now;

        var origin = originCapture.Capture();

        InternalCommandMessage row;
        try
        {
            row = InternalCommandMessage.FromCommand(command, scheduledOn, now, origin);
        }
        catch (NotSupportedException ex)
        {
            // System.Text.Json reports an unserializable payload this way. It is a programming error
            // in the command's shape, but it must not take down the handler that scheduled it: the
            // caller decides whether a command it cannot queue is fatal.
            LogSerializationFailed(logger, command.GetType().FullName ?? command.GetType().Name, ex);
            return Result.Failure<Guid>(SerializationError(command.GetType().Name));
        }

        // With an owner the row goes to the database that owns it, so it commits with the caller's
        // change; with none, to the one configured source, as before.
        DataSourceKey target;
        if (owner is null)
        {
            target = tableTargets.Home(_settings.DataSource, _settings.DatabaseName);
        }
        else
        {
            try
            {
                target = tableTargets.OwnedBy(owner, nameof(InternalCommandScheduler));
            }
            catch (InvalidOperationException ex)
            {
                // A programming error in the caller (an owner no data source registers), reported the
                // way an unserializable command is: the caller decides whether it is fatal.
                LogUnknownOwner(logger, row.CommandType, owner.FullName ?? owner.Name, ex);
                return Result.Failure<Guid>(UnknownOwnerError(command.GetType().Name, owner));
            }
        }

        var context = dbContextFactory.GetDbContext(target);

        // EF DbSet.Add is intentionally synchronous (in-memory); AddAsync is only for special value generators (EF guidance).
        context.Set<InternalCommandMessage>().Add(row);

        if (context.Database.CurrentTransaction is not null)
        {
            // Enrolled only. The caller's next save writes the row, or the transactional pipeline
            // saves it just before the commit when no save follows, so it commits atomically with
            // the aggregate change. Signalling now would only buy a query against a transaction that
            // has not committed, so the wake is owed instead: the unit of work releases it once after
            // a successful commit and drops it on rollback.
            EnrolledCommandWake.Defer(context, signal);
            LogEnrolled(logger, row.Id, row.CommandType, scheduledOn);
            return Result.Success(row.Id);
        }

        // Saved as the scheduling user. The row itself is neither auditable nor an aggregate root,
        // but the context is the one the calling handler's repositories share, so anything else it
        // has pending is flushed by this save too and must be stamped with the real user, not as
        // the system.
        await context.SaveChangesAsync(origin.UserId, cancellationToken).ConfigureAwait(false);

        // Signalled whether or not the row is due yet. A due row runs on the wake; a not-yet-due row
        // costs one fetch and re-arms the processor's smart wait on its ScheduledOn, which it would
        // otherwise only learn at the next polling interval and so run late.
        signal.Signal();

        LogScheduled(logger, row.Id, row.CommandType, scheduledOn);
        return Result.Success(row.Id);
    }

    private static Error SerializationError(string commandType) =>
        Error.Unexpected(
            "InternalCommands.NotSerializable",
            $"The command '{commandType}' could not be serialized to JSON and was not scheduled.");

    private static Error UnknownOwnerError(string commandType, Type owner) =>
        Error.Unexpected(
            "InternalCommands.UnknownOwner",
            $"The command '{commandType}' names the owner '{owner.FullName}', which no data source owns, and was not scheduled.");

    [LoggerMessage(Level = LogLevel.Error, Message = "Internal command {CommandType} names the owner {Owner}, which no data source owns, and was not scheduled; name an entity the calling module saves")]
    private static partial void LogUnknownOwner(ILogger logger, string commandType, string owner, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Internal command {CommandId} ({CommandType}) enrolled in the caller's transaction for {ScheduledOn:O}")]
    private static partial void LogEnrolled(ILogger logger, Guid commandId, string commandType, DateTime scheduledOn);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Internal command {CommandId} ({CommandType}) scheduled for {ScheduledOn:O}")]
    private static partial void LogScheduled(ILogger logger, Guid commandId, string commandType, DateTime scheduledOn);

    [LoggerMessage(Level = LogLevel.Error, Message = "Internal command {CommandType} could not be serialized and was not scheduled; give it a JSON round-trippable shape")]
    private static partial void LogSerializationFailed(ILogger logger, string commandType, Exception exception);
}
