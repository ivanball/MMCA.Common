using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Dynamic.Core;

namespace MMCA.Common.Application.Services.Filtering;

/// <summary>
/// Filter strategy for an enumeration column (and its nullable twin, and the enumeration leaf of a
/// nested path). The client sends the member NAME, matched case-insensitively
/// (<c>filters[Status].value=closed</c>), and the strategy compares the column with the typed
/// enumeration constant, never through <c>ToString()</c> or a cast to string, so EF Core translates
/// the predicate whether the column is stored as the provider's integer or as text through a value
/// conversion.
/// <para>
/// Supports EQUALS, NOT EQUALS, IN (comma-separated names) and the IS EMPTY / IS NOT EMPTY null
/// checks the numeric strategies support. IS and IS NOT are accepted as synonyms of EQUALS and
/// NOT EQUALS, because a grid's enumeration column sends them. A value that is not a declared member
/// name is refused by <c>QueryFilterService.ValidateFilters</c> as a 400, and so is a numeric string,
/// defined value or not: filtering is by name only, so the wire never depends on member numbering.
/// </para>
/// <para>
/// <c>[Flags]</c> combinations are out of scope: a value names exactly one declared member, and the
/// comparison is plain equality, so a combined value is neither parsed nor matched bit by bit.
/// </para>
/// </summary>
/// <typeparam name="TEnum">The enumeration type.</typeparam>
/// <param name="nullableColumn">
/// Whether the column is <see cref="Nullable{T}"/>: the IN list is then built of nullable members,
/// because <c>Contains</c> needs the list's element type to be the column's own type.
/// </param>
internal sealed class EnumFilterStrategy<TEnum>(bool nullableColumn) : IFilterStrategy
    where TEnum : struct, Enum
{
    /// <summary>
    /// The declared member names, case-insensitive. When two names differ only in casing the first
    /// declared one wins, which is the only member a case-insensitive name can address.
    /// </summary>
    private static readonly FrozenDictionary<string, TEnum> Members = BuildMembers();

    /// <inheritdoc />
    public IReadOnlySet<string> SupportedOperators { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "EQUALS", "NOT EQUALS", "IS", "IS NOT", "IN", "IS EMPTY", "IS NOT EMPTY"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc />
    public bool CanParseValue(string op, string value) =>
        FilterValueParser.CanParse(op, value, ParseName);

    /// <inheritdoc />
    public IQueryable<T> Apply<T>(IQueryable<T> query, string property, string op, string value)
        => op switch
        {
            "EQUALS" or "IS" when TryParseName(value, out var member) => query.Where(DynamicQueryConfig.Parameterized, $"{property} == @0", member),
            "NOT EQUALS" or "IS NOT" when TryParseName(value, out var member) => query.Where(DynamicQueryConfig.Parameterized, $"{property} != @0", member),
            "IS EMPTY" => query.Where(DynamicQueryConfig.Parameterized, $"{property} == null"),
            "IS NOT EMPTY" => query.Where(DynamicQueryConfig.Parameterized, $"{property} != null"),
            "IN" => ApplyIn(query, property, value),
            _ => query
        };

    private IQueryable<T> ApplyIn<T>(IQueryable<T> query, string property, string value)
    {
        var members = FilterValueParser.ParseList(value, ParseName);
        if (members.Count == 0)
            return query;

        object list = nullableColumn ? members.ConvertAll(member => (TEnum?)member) : members;
        return query.Where(DynamicQueryConfig.Parameterized, $"@0.Contains({property})", list);
    }

    private static bool TryParseName(string value, out TEnum member) =>
        Members.TryGetValue(value.Trim(), out member);

    private static TEnum? ParseName(string value) =>
        TryParseName(value, out var member) ? member : null;

    private static FrozenDictionary<string, TEnum> BuildMembers()
    {
        var members = new Dictionary<string, TEnum>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Enum.GetNames<TEnum>())
            members.TryAdd(name, Enum.Parse<TEnum>(name));

        return members.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Builds the closed <see cref="EnumFilterStrategy{TEnum}"/> for a property type at runtime.
/// <c>QueryFilterService</c> calls this on a filter key whose resolved type has no built-in strategy,
/// so every enumeration filters by name with no per-enumeration registration.
/// </summary>
internal static class EnumFilterStrategy
{
    /// <summary>
    /// Creates the strategy for <paramref name="propertyType"/> when it is (or wraps in
    /// <see cref="Nullable{T}"/>) an enumeration.
    /// </summary>
    /// <param name="propertyType">The resolved filter value type.</param>
    /// <param name="strategy">The strategy when the type is an enumeration.</param>
    /// <returns><see langword="true"/> when a strategy was created.</returns>
    internal static bool TryCreate(Type propertyType, [NotNullWhen(true)] out IFilterStrategy? strategy)
    {
        var underlying = Nullable.GetUnderlyingType(propertyType);
        var enumType = underlying ?? propertyType;
        if (enumType.IsEnum)
        {
            strategy = (IFilterStrategy)Activator.CreateInstance(
                typeof(EnumFilterStrategy<>).MakeGenericType(enumType),
                args: [underlying is not null])!;
            return true;
        }

        strategy = null;
        return false;
    }
}
