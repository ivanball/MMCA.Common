using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.InternalCommands;

/// <summary>
/// Schedules an <see cref="IInternalCommand"/> for durable, deferred execution: the command is
/// written to the host's <c>InternalCommands</c> table and executed later by the framework's
/// processor through the ordinary CQRS pipeline.
/// <para>
/// The write rides the caller's own unit of work. Scheduling from inside an <c>ITransactional</c>
/// command therefore commits with the aggregate change or rolls back with it: a transaction that
/// aborts schedules nothing. This is the same atomicity guarantee the outbox gives an event, applied
/// to work the host wants to do rather than to a message it wants to publish.
/// </para>
/// </summary>
public interface IInternalCommandScheduler
{
    /// <summary>
    /// Schedules <paramref name="command"/> to run at <paramref name="runAt"/>, or as soon as the
    /// processor next polls when that is <see langword="null"/> or already in the past.
    /// </summary>
    /// <param name="command">
    /// The command to run later. Its payload must round-trip through JSON and hold no reference cycle:
    /// a cycle (in practice an entity graph on the payload) throws a <c>JsonException</c> rather than
    /// returning a failure, because it is a modelling error, not a runtime condition. Carry identifiers.
    /// </param>
    /// <param name="runAt">
    /// The earliest instant the command may run, converted to UTC. <see langword="null"/> means
    /// "as soon as possible". The processor never runs a row before this instant, and makes no
    /// promise about how long after it a busy queue takes to get there.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The id of the scheduled row on success, which is the handle
    /// <see cref="IInternalCommandAdministration"/> takes; a failure when the command is null or
    /// System.Text.Json rejects its payload type as unsupported. A reference cycle in the payload
    /// (see <paramref name="command"/>) and a save that fails to write the row both throw rather
    /// than returning a failure.
    /// </returns>
    /// <remarks>
    /// <b>When the write is persisted.</b> With a transaction active on the target data source the
    /// row is only enrolled: the caller's next save writes it, and when none follows (a command
    /// scheduled after the handler's last save), the transactional pipeline saves it just before the
    /// commit, so it still commits with the aggregate change. That pipeline refuses to commit any
    /// OTHER change left unsaved, so a handler cannot rely on it to save its own work. With no transaction active the row
    /// is saved immediately, which flushes anything else pending on that context exactly as calling
    /// the unit of work's own save would. Schedule inside an <c>ITransactional</c> command, or after
    /// your own save, when that distinction matters.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Grandfathered public overload released after the v1.152 baseline while RS0026/RS0027 were off; changing its signature is a breaking change (RS0026/RS0027 baseline)")]
    Task<Result<Guid>> ScheduleAsync(
        IInternalCommand command,
        DateTimeOffset? runAt = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Schedules <paramref name="command"/> to run after <paramref name="delay"/> has elapsed.
    /// A delay of zero or less means "as soon as possible".
    /// </summary>
    /// <param name="command">
    /// The command to run later. Its payload must round-trip through JSON and hold no reference cycle:
    /// a cycle (in practice an entity graph on the payload) throws a <c>JsonException</c> rather than
    /// returning a failure, because it is a modelling error, not a runtime condition. Carry identifiers.
    /// </param>
    /// <param name="delay">How long from now the command becomes eligible to run.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The id of the scheduled row on success; otherwise the same failures and throws as the
    /// <c>runAt</c> overload, to which this one delegates.
    /// </returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Grandfathered public overload released after the v1.152 baseline while RS0026/RS0027 were off; changing its signature is a breaking change (RS0026/RS0027 baseline)")]
    Task<Result<Guid>> ScheduleAsync(
        IInternalCommand command,
        TimeSpan delay,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Schedules a command that belongs with <typeparamref name="TOwner"/>: the row is written to the
    /// data source that owns <typeparamref name="TOwner"/>, in the caller's transaction, so the entity
    /// change and its deferred command commit or roll back together. Use it in a host with a database
    /// per module, where the owner-less <see cref="ScheduleAsync(IInternalCommand, DateTimeOffset?, CancellationToken)"/>
    /// writes to the one configured source and so needs a second commit.
    /// </summary>
    /// <typeparam name="TOwner">The entity the command belongs with; its data source receives the row.</typeparam>
    /// <param name="command">The command to run later.</param>
    /// <param name="runAt">The earliest instant to run it, or <see langword="null"/> for as soon as possible.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The scheduled command's id, or a failure (an owner no data source is registered for included).</returns>
    /// <remarks>
    /// The default implementation ignores the owner and calls the owner-less overload, so an
    /// existing implementation (a hand-written test double, for example) keeps compiling. The
    /// framework's scheduler overrides it.
    /// </remarks>
    Task<Result<Guid>> ScheduleForAsync<TOwner>(
        IInternalCommand command,
        DateTimeOffset? runAt,
        CancellationToken cancellationToken)
        where TOwner : class =>
        ScheduleAsync(command, runAt, cancellationToken);

    /// <summary>
    /// Schedules a command that belongs with <typeparamref name="TOwner"/> to run after a delay; see
    /// <see cref="ScheduleForAsync{TOwner}(IInternalCommand, DateTimeOffset?, CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TOwner">The entity the command belongs with; its data source receives the row.</typeparam>
    /// <param name="command">The command to run later.</param>
    /// <param name="delay">How long to wait before it may run.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The scheduled command's id, or a failure (an owner no data source is registered for included).</returns>
    Task<Result<Guid>> ScheduleForAsync<TOwner>(
        IInternalCommand command,
        TimeSpan delay,
        CancellationToken cancellationToken)
        where TOwner : class =>
        ScheduleAsync(command, delay, cancellationToken);
}
