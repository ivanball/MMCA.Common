namespace MMCA.Common.Application.Services.Filtering;

/// <summary>
/// Defines a strategy for applying query filters against a specific property type. Internal: the
/// strategy table in <see cref="QueryFilterService"/> is fixed, so only the framework's own
/// strategies implement it.
/// </summary>
internal interface IFilterStrategy
{
    /// <summary>
    /// Applies a filter predicate to the query (Dynamic LINQ for most strategies; the e-mail strategy
    /// builds the expression tree directly).
    /// </summary>
    /// <typeparam name="T">The entity type being queried.</typeparam>
    /// <param name="query">The queryable to filter.</param>
    /// <param name="property">The entity property name or path to filter on.</param>
    /// <param name="op">The operator (e.g. "EQUALS", "CONTAINS"), already uppercased by the caller.</param>
    /// <param name="value">The filter value as a string, parsed by each strategy.</param>
    /// <returns>
    /// The filtered queryable, or the original query when the operator is unrecognized or the value
    /// cannot be applied.
    /// </returns>
    IQueryable<T> Apply<T>(IQueryable<T> query, string property, string op, string value);

    /// <summary>
    /// The set of operator names this strategy supports (e.g., "EQUALS", "CONTAINS"), which
    /// <c>QueryFilterService.ValidateFilters</c> checks before the strategy is applied.
    /// </summary>
    IReadOnlySet<string> SupportedOperators { get; }

    /// <summary>
    /// Whether <paramref name="value"/> is usable for <paramref name="op"/> on this strategy's type.
    /// </summary>
    /// <param name="op">The operator, already uppercased by the caller.</param>
    /// <param name="value">The raw filter value.</param>
    /// <returns><see langword="true"/> when the value can be applied.</returns>
    /// <remarks>
    /// <para>
    /// <see cref="Apply{T}"/> silently returns the query unfiltered when it cannot parse a value,
    /// which fails open: unvalidated, <c>?filters[Id].operator=equals&amp;filters[Id].value=abc</c> would return the whole result set
    /// instead of no matches. Validating up front turns that into a 400, so an unparseable value can
    /// never widen a response.
    /// </para>
    /// <para>
    /// Defaults to <see langword="true"/> for a strategy whose <see cref="Apply{T}"/> never parses
    /// the value into another type (the e-mail strategy compares the raw text).
    /// </para>
    /// </remarks>
    bool CanParseValue(string op, string value) => true;
}
