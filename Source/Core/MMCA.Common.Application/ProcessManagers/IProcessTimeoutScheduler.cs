using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.ProcessManagers;

/// <summary>
/// Arms a process timeout: schedules its internal command to run once the window has elapsed.
/// Registered by <c>AddProcessManagers()</c>.
/// </summary>
public interface IProcessTimeoutScheduler
{
    /// <summary>
    /// Schedules <paramref name="timeout"/> to run <paramref name="after"/> from now. The write inherits
    /// the internal command scheduler's atomicity: enrolled in the active transaction when there is one,
    /// saved outright otherwise.
    /// </summary>
    /// <typeparam name="TProcessId">The process aggregate's identifier type.</typeparam>
    /// <param name="timeout">The timeout command to schedule.</param>
    /// <param name="after">How long from now the timeout becomes due; strictly positive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The scheduled row's id; a <c>ProcessManagers.TimeoutNotInFuture</c> validation failure when
    /// <paramref name="after"/> is zero or negative; or the internal command scheduler's own failure.
    /// </returns>
    Task<Result<Guid>> ArmAsync<TProcessId>(
        IProcessTimeoutCommand<TProcessId> timeout,
        TimeSpan after,
        CancellationToken cancellationToken = default)
        where TProcessId : notnull;

    /// <summary>
    /// Arms a timeout that belongs with <typeparamref name="TOwner"/>: the row is written to the data
    /// source that owns <typeparamref name="TOwner"/>, in the caller's transaction, so the process change
    /// and its timeout commit or roll back together. Use it in a host with a database per module, where
    /// <see cref="ArmAsync"/> writes to the one configured source and so needs a second commit.
    /// </summary>
    /// <typeparam name="TOwner">The entity the timeout belongs with, normally the process aggregate.</typeparam>
    /// <typeparam name="TProcessId">The process aggregate's identifier type.</typeparam>
    /// <param name="timeout">The timeout command to schedule.</param>
    /// <param name="after">How long from now the timeout becomes due; strictly positive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The same results as <see cref="ArmAsync"/>, plus the internal command scheduler's failure for an
    /// owner no data source is registered for.
    /// </returns>
    /// <remarks>
    /// The default implementation ignores the owner and calls <see cref="ArmAsync"/>, so an existing
    /// implementation (a hand-written test double, for example) keeps compiling.
    /// </remarks>
    Task<Result<Guid>> ArmForAsync<TOwner, TProcessId>(
        IProcessTimeoutCommand<TProcessId> timeout,
        TimeSpan after,
        CancellationToken cancellationToken)
        where TOwner : class
        where TProcessId : notnull =>
        ArmAsync(timeout, after, cancellationToken);
}
