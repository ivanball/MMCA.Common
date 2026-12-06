namespace MMCA.Common.Application.UseCases.Contracts;

/// <summary>
/// Handles a command (mutation) and returns a result. Implementations are registered by the module
/// assembly scan (the generic CRUD handlers by <c>AddEntityCrud</c>, <c>AddEntityUpdateVerb</c> and
/// <c>AddEntityUpdate</c>; the framework's own handlers by <c>AddApplication</c>,
/// <c>AddNotificationApplicationServices</c> and <c>AddWebhookDelivery</c>) and wrapped by decorators (view-as, feature gate, authorization, logging,
/// validation, timeout, transactional), plus caching when the host opts in with <c>AddQueryCaching</c>
/// and profiling when it opts in with <c>AddApplicationProfiling</c>.
/// </summary>
/// <typeparam name="TCommand">The command type containing the mutation parameters.</typeparam>
/// <typeparam name="TResult">The result type (typically <c>Result</c> or <c>Result&lt;T&gt;</c>).</typeparam>
public interface ICommandHandler<in TCommand, TResult>
{
    /// <summary>
    /// Executes the command.
    /// </summary>
    /// <param name="command">The command to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result of the command execution.</returns>
    Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default);
}
