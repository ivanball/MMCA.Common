using System.Collections.Frozen;
using System.Linq.Dynamic.Core;

namespace MMCA.Common.Application.Services.Filtering;

/// <summary>
/// Filter strategy for <see cref="Guid"/> and <see cref="Nullable{Guid}"/> properties.
/// Supports equality operators, the comma-separated IN set, and the IS EMPTY / IS NOT EMPTY null
/// checks (meaningful for <see cref="Nullable{Guid}"/> columns). GUIDs have no meaningful ordering,
/// so no comparison or range operators are provided. Silently returns the unfiltered query if the
/// value cannot be parsed as a GUID.
/// </summary>
/// <param name="nullableColumn">
/// Whether the column is <see cref="Nullable{T}"/>: the IN list is then built of nullable values,
/// because <c>Contains</c> needs the list's element type to be the column's own type.
/// </param>
internal sealed class GuidFilterStrategy(bool nullableColumn) : IFilterStrategy
{
    public IReadOnlySet<string> SupportedOperators { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "EQUALS", "NOT EQUALS", "IN", "IS EMPTY", "IS NOT EMPTY"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc />
    public bool CanParseValue(string op, string value) =>
        FilterValueParser.CanParse(op, value, ParseGuid);

    public IQueryable<T> Apply<T>(IQueryable<T> query, string property, string op, string value)
        => op switch
        {
            "EQUALS" when Guid.TryParse(value, out var g) => query.Where(DynamicQueryConfig.Parameterized, $"{property} == @0", g),
            "NOT EQUALS" when Guid.TryParse(value, out var g) => query.Where(DynamicQueryConfig.Parameterized, $"{property} != @0", g),
            "IS EMPTY" => query.Where(DynamicQueryConfig.Parameterized, $"{property} == null"),
            "IS NOT EMPTY" => query.Where(DynamicQueryConfig.Parameterized, $"{property} != null"),
            // IN parses a comma-separated set rather than a single scalar.
            "IN" => ApplyIn(query, property, value),
            _ => query
        };

    private IQueryable<T> ApplyIn<T>(IQueryable<T> query, string property, string value)
    {
        var values = FilterValueParser.ParseList(value, ParseGuid);
        if (values.Count == 0)
            return query;

        return nullableColumn
            ? query.WhereIn(property, values.ConvertAll(item => (Guid?)item))
            : query.WhereIn(property, values);
    }

    private static Guid? ParseGuid(string s) => Guid.TryParse(s, out var g) ? g : null;
}
