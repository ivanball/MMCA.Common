namespace MMCA.Common.Application.UseCases.Contracts;

/// <summary>
/// Handles a query (read operation) and returns a result. Implementations are registered by the
/// module assembly scan (the framework's notification queries by
/// <c>AddNotificationApplicationServices</c>) and wrapped by decorators (feature gate, authorization, logging,
/// validation, timeout), plus caching when the host opts in with <c>AddQueryCaching</c> and
/// profiling when it opts in with <c>AddApplicationProfiling</c>.
/// </summary>
/// <typeparam name="TQuery">The query type containing the read parameters.</typeparam>
/// <typeparam name="TResult">The result type.</typeparam>
public interface IQueryHandler<in TQuery, TResult>
{
    /// <summary>
    /// Executes the query.
    /// </summary>
    /// <param name="query">The query to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The query result.</returns>
    Task<TResult> HandleAsync(TQuery query, CancellationToken cancellationToken = default);
}
