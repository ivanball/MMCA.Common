using System.Collections.Frozen;
using System.Globalization;
using System.Linq.Dynamic.Core;
using System.Numerics;

namespace MMCA.Common.Application.Services.Filtering;

/// <summary>
/// Filter strategy for the numeric property types (<see cref="int"/>, <see cref="long"/> and
/// <see cref="decimal"/>, each with its nullable twin). Supports equality and numeric comparison
/// operators, the comma-separated IN set, an inclusive BETWEEN range, and the IS EMPTY /
/// IS NOT EMPTY null checks. One generic type serves all three, so a new operator is written once.
/// </summary>
/// <remarks>
/// Values parse through <see cref="IParsable{TSelf}"/> with <see cref="CultureInfo.InvariantCulture"/>,
/// which keeps each type's own default number style (<see cref="NumberStyles.Integer"/> for
/// <see cref="int"/> and <see cref="long"/>, <see cref="NumberStyles.Number"/> for
/// <see cref="decimal"/>), so the filter DSL means the same thing under every request culture. An
/// unparseable value leaves the query unfiltered; <c>QueryFilterService.ValidateFilters</c> refuses
/// it first through <see cref="CanParseValue"/>.
/// </remarks>
/// <typeparam name="TNumber">The numeric value type the filtered property holds.</typeparam>
/// <param name="nullableColumn">
/// Whether the column is <see cref="Nullable{T}"/>: the IN list is then built of nullable values,
/// because <c>Contains</c> needs the list's element type to be the column's own type.
/// </param>
internal sealed class NumericFilterStrategy<TNumber>(bool nullableColumn) : IFilterStrategy
    where TNumber : struct, INumber<TNumber>
{
    /// <inheritdoc />
    public IReadOnlySet<string> SupportedOperators { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "EQUALS", "NOT EQUALS", "GREATER THAN", "LESS THAN",
        "GREATER THAN OR EQUAL", "LESS THAN OR EQUAL", "IN", "BETWEEN",
        "IS EMPTY", "IS NOT EMPTY"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc />
    public bool CanParseValue(string op, string value) =>
        FilterValueParser.CanParse(op, value, Parse);

    /// <inheritdoc />
    public IQueryable<T> Apply<T>(IQueryable<T> query, string property, string op, string value)
        => op switch
        {
            "EQUALS" when TryParse(value, out var v) => query.Where(DynamicQueryConfig.Parameterized, $"{property} == @0", v),
            "NOT EQUALS" when TryParse(value, out var v) => query.Where(DynamicQueryConfig.Parameterized, $"{property} != @0", v),
            "GREATER THAN" when TryParse(value, out var v) => query.Where(DynamicQueryConfig.Parameterized, $"{property} > @0", v),
            "LESS THAN" when TryParse(value, out var v) => query.Where(DynamicQueryConfig.Parameterized, $"{property} < @0", v),
            "GREATER THAN OR EQUAL" when TryParse(value, out var v) => query.Where(DynamicQueryConfig.Parameterized, $"{property} >= @0", v),
            "LESS THAN OR EQUAL" when TryParse(value, out var v) => query.Where(DynamicQueryConfig.Parameterized, $"{property} <= @0", v),
            "IS EMPTY" => query.Where(DynamicQueryConfig.Parameterized, $"{property} == null"),
            "IS NOT EMPTY" => query.Where(DynamicQueryConfig.Parameterized, $"{property} != null"),
            // IN/BETWEEN parse a list rather than a single scalar; handle them out of the main switch.
            _ => ApplyInOrRange(query, property, op, value)
        };

    private static bool TryParse(string value, out TNumber result) =>
        TNumber.TryParse(value, CultureInfo.InvariantCulture, out result);

    private IQueryable<T> ApplyInOrRange<T>(IQueryable<T> query, string property, string op, string value)
        => op switch
        {
            "IN" => ApplyIn(query, property, value),
            "BETWEEN" => ApplyBetween(query, property, value),
            _ => query
        };

    private IQueryable<T> ApplyIn<T>(IQueryable<T> query, string property, string value)
    {
        var values = FilterValueParser.ParseList(value, Parse);
        if (values.Count == 0)
            return query;

        object list = nullableColumn ? values.ConvertAll(item => (TNumber?)item) : values;
        return query.Where(DynamicQueryConfig.Parameterized, $"@0.Contains({property})", list);
    }

    private static IQueryable<T> ApplyBetween<T>(IQueryable<T> query, string property, string value)
    {
        // BETWEEN takes exactly two comma-separated bounds ("min,max"), inclusive on both ends.
        var bounds = FilterValueParser.ParseList(value, Parse);
        return bounds.Count == 2
            ? query.Where(DynamicQueryConfig.Parameterized, $"{property} >= @0 && {property} <= @1", bounds[0], bounds[1])
            : query;
    }

    private static TNumber? Parse(string s) =>
        TryParse(s, out var v) ? v : null;
}
