using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that wraps command execution in a database transaction when the command
/// implements the <see cref="ITransactional"/> marker interface. Commands that do not
/// implement <see cref="ITransactional"/> pass through without transactional wrapping.
/// <para>
/// On success the transaction is committed; on a failure result it is rolled back, and on any
/// exception it is rolled back before the exception propagates. This ensures atomicity for multi-step mutations (e.g. creating
/// an order with inventory reservations) without requiring explicit transaction management
/// in each handler. The handler still saves its own work; at commit, only an internal-command row
/// scheduled after its last save is flushed, and any other unsaved change fails the command (see
/// <see cref="IUnitOfWork.ExecuteInTransactionAsync{TResult}"/>).
/// </para>
/// </summary>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TResult">The result type returned by the handler.</typeparam>
public sealed class TransactionalCommandDecorator<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    IUnitOfWork unitOfWork) : ICommandHandler<TCommand, TResult>
{
    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        // Only wrap in a transaction if the command opts in via the ITransactional marker
        if (command is not ITransactional)
            return await inner.HandleAsync(command, cancellationToken).ConfigureAwait(false);

        return await unitOfWork.ExecuteInTransactionAsync(
            ct => inner.HandleAsync(command, ct),
            cancellationToken).ConfigureAwait(false);
    }
}
