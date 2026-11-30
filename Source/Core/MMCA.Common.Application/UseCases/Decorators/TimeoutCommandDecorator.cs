using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that enforces a per-command execution budget. Commands that do not implement
/// <see cref="IHasTimeout"/> pass through unchanged. When a command does, the decorator links a
/// cancellation source to the caller's token, cancels it after <see cref="IHasTimeout.Timeout"/>,
/// and converts the resulting cancellation into a failure result with
/// <see cref="ErrorType.Unavailable"/> and the code <c>Request.TimedOut</c>.
/// <para>
/// An expired budget means the work (usually a dependency such as the database) did not answer in
/// time, not that the request was wrong, so it is <see cref="ErrorType.Unavailable"/>: HTTP 503 at
/// the edge, which a caller may retry later. The machine-readable <c>Request.TimedOut</c> code tells
/// a timeout apart from other outages.
/// </para>
/// <para>
/// Registered inside validation and outside the transaction, so the budget covers the database
/// work (the part that actually hangs) without charging the caller for validation, and an expired
/// budget cancels the transaction rather than leaving it open.
/// </para>
/// <para>
/// A budget of <see cref="TimeSpan.Zero"/> or less is treated as "no budget" and passes through
/// with the caller's token untouched: a misconfigured value must not fail every request instantly.
/// Cancellation raised by the CALLER's token is rethrown unchanged, so a genuinely aborted request
/// still surfaces exactly as the inner handler would; only the decorator's own budget becomes a
/// failure result.
/// </para>
/// </summary>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TResult">The result type (typically <see cref="Result"/> or <see cref="Result{T}"/>).</typeparam>
public sealed class TimeoutCommandDecorator<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner) : ICommandHandler<TCommand, TResult>
{
    /// <inheritdoc />
    public Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default) =>
        TimeoutBudget.RunAsync(command, "command", inner.HandleAsync, cancellationToken);
}
