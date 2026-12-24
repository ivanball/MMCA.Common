namespace MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

/// <summary>
/// Abstracts IQueryable operations that would otherwise require a direct
/// dependency on Entity Framework Core in the Application layer.
/// </summary>
public interface IQueryableExecutor
{
    /// <summary>
    /// Eagerly loads a navigation property by its dot-separated path. The EF implementation also
    /// switches the query to split-query mode when the path reaches a collection, using the same
    /// heuristic as specification includes.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The queryable to apply the include to.</param>
    /// <param name="navigationPropertyPath">The navigation property path (e.g. "Category" or "Order.OrderLines").</param>
    /// <returns>The queryable with the include applied.</returns>
    IQueryable<T> Include<T>(IQueryable<T> query, string navigationPropertyPath)
        where T : class;

    /// <summary>
    /// Requests EF Core split-query behavior so collection includes load in separate SQL statements.
    /// Required when paginating (Skip/Take) a query that has collection includes — single-query mode
    /// otherwise truncates/mis-correlates child rows (list reads come back with empty collections).
    /// No-op for non-EF (in-memory) queryables.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The queryable to switch to split-query mode.</param>
    /// <returns>The queryable in split-query mode (EF), or unchanged (in-memory).</returns>
    IQueryable<T> AsSplitQuery<T>(IQueryable<T> query)
        where T : class;

    /// <summary>
    /// Names the use case that is running (<c>QueryTagScope</c>) in the query's SQL, for a query that
    /// started from the repository's raw query, which carries no name. Returns the query unchanged when
    /// no use case is known.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The queryable to name.</param>
    /// <returns>The named queryable; by default the same instance.</returns>
    IQueryable<T> TagWithUseCase<T>(IQueryable<T> query)
        where T : class
        => query;

    /// <summary>Materializes a queryable into a list asynchronously.</summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="query">The queryable to materialize.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The materialized list.</returns>
    Task<List<T>> ToListAsync<T>(IQueryable<T> query, CancellationToken cancellationToken = default);

    /// <summary>Returns the count of elements in the queryable asynchronously.</summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="query">The queryable to count.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The element count.</returns>
    Task<int> CountAsync<T>(IQueryable<T> query, CancellationToken cancellationToken = default);
}
