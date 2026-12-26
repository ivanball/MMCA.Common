using System.Linq.Dynamic.Core;

namespace MMCA.Common.Application.Services.Filtering;

/// <summary>
/// Shared <see cref="ParsingConfig"/> for every System.Linq.Dynamic.Core call in the query pipeline
/// (the filter strategies and <c>QueryFieldService.ApplySorting</c>).
/// <para>
/// Dynamic LINQ defaults <see cref="ParsingConfig.UseParameterizedNamesInDynamicQuery"/> to
/// <see langword="false"/>, which turns each <c>@0</c> argument into a <c>ConstantExpression</c>.
/// EF inlines constants, so <c>filters["Name"] = ("EQUALS", "Widget")</c> emitted
/// <c>WHERE [Name] = 'Widget'</c>: a distinct SQL string per distinct filter value, which costs a
/// SQL Server plan-cache entry per value and misses EF's compiled-query cache on every request.
/// With the flag on, the value is reached through a member access instead, so EF parameterizes it
/// and one plan serves every value. <c>QueryParameterizationTests</c> is the guard.
/// </para>
/// <para>
/// The flag covers primitives only: a list, an enumeration member and a typed identifier stay
/// constants. <see cref="WhereIn"/> and <see cref="WhereCompared"/> hand those over as the property of
/// a holder object, the same member access a C# closure compiles to, so EF parameterizes them too.
/// </para>
/// </summary>
internal static class DynamicQueryConfig
{
    /// <summary>The single instance every dynamic-LINQ call site passes; building one per call would reintroduce the parse cost this avoids.</summary>
    internal static readonly ParsingConfig Parameterized = new()
    {
        UseParameterizedNamesInDynamicQuery = true,
    };

    /// <summary>Keeps the rows whose <paramref name="property"/> is one of <paramref name="values"/>.</summary>
    /// <typeparam name="T">The row type.</typeparam>
    /// <typeparam name="TValue">The column's own type, nullable when the column is.</typeparam>
    /// <param name="query">The query to filter.</param>
    /// <param name="property">The property path.</param>
    /// <param name="values">The accepted values.</param>
    /// <returns>The filtered query.</returns>
    internal static IQueryable<T> WhereIn<T, TValue>(this IQueryable<T> query, string property, List<TValue> values) =>
        query.Where(Parameterized, $"@0.Value.Contains({property})", new FilterArgument<List<TValue>>(values));

    /// <summary>Compares <paramref name="property"/> with a value the flag leaves as a constant.</summary>
    /// <typeparam name="T">The row type.</typeparam>
    /// <typeparam name="TValue">The value's type.</typeparam>
    /// <param name="query">The query to filter.</param>
    /// <param name="property">The property path.</param>
    /// <param name="comparison">The dynamic-LINQ operator, <c>==</c> or <c>!=</c>.</param>
    /// <param name="value">The value to compare with.</param>
    /// <returns>The filtered query.</returns>
    internal static IQueryable<T> WhereCompared<T, TValue>(this IQueryable<T> query, string property, string comparison, TValue value)
        where TValue : struct =>
        query.Where(Parameterized, $"{property} {comparison} @0.Value", new FilterArgument<TValue>(value));

    /// <summary>The holder whose property EF reads as a query parameter.</summary>
    /// <typeparam name="TValue">The held value's type.</typeparam>
    /// <param name="value">The held value.</param>
    private sealed class FilterArgument<TValue>(TValue value)
    {
        /// <summary>Gets the held value.</summary>
        public TValue Value { get; } = value;
    }
}
