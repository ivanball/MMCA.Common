namespace MMCA.Common.Application.Services.Filtering;

/// <summary>
/// Parses the comma-separated value list carried by the <c>IN</c> filter operator into a typed
/// list. Validation (<see cref="CanParse{T}(string, string, Func{string, T?})"/>) refuses a list
/// with ANY unparseable item, exactly as it refuses a malformed <c>BETWEEN</c> range, so a validated
/// list always parses whole. <see cref="ParseList{T}(string, Func{string, T?})"/> still skips an
/// unparseable item for a caller that applies filters without validating them.
/// </summary>
internal static class FilterValueParser
{
    private static readonly char[] Separator = [','];

    /// <summary>Parses a comma-separated list of value-type items (e.g. int, Guid).</summary>
    /// <typeparam name="T">The value type each item parses to.</typeparam>
    /// <param name="value">The raw comma-separated value.</param>
    /// <param name="parse">Parses one item, returning <see langword="null"/> when it is unparseable.</param>
    /// <returns>The successfully parsed items, in order.</returns>
    public static List<T> ParseList<T>(string value, Func<string, T?> parse)
        where T : struct
    {
        var result = new List<T>();
        if (string.IsNullOrWhiteSpace(value))
            return result;

        foreach (var part in value.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (parse(part) is { } parsed)
                result.Add(parsed);
        }

        return result;
    }

    /// <summary>Parses a comma-separated list of non-empty strings.</summary>
    public static List<string> ParseStringList(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];

        return [.. value.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    /// <summary>
    /// Whether a value-type strategy can apply <paramref name="value"/> under <paramref name="op"/>,
    /// following the shape every built-in strategy shares: presence checks ignore the value, IN needs
    /// at least one item and every item to parse, BETWEEN needs exactly two segments that both parse,
    /// and every other operator needs the single scalar to parse.
    /// </summary>
    /// <typeparam name="T">The value type each item parses to.</typeparam>
    /// <param name="op">The operator, already uppercased by the caller.</param>
    /// <param name="value">The raw filter value.</param>
    /// <param name="parse">Parses one item, returning <see langword="null"/> when it is unparseable.</param>
    /// <returns><see langword="true"/> when the value is usable for that operator.</returns>
    public static bool CanParse<T>(string op, string value, Func<string, T?> parse)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(parse);

        return op switch
        {
            "IS EMPTY" or "IS NOT EMPTY" => true,
            "IN" => EveryItemParses(value, parse),
            "BETWEEN" => HasExactlyTwoBounds(value, parse),
            _ => parse(value) is not null,
        };
    }

    /// <summary>
    /// Whether <paramref name="value"/> holds at least one item and every item parses.
    /// </summary>
    /// <remarks>
    /// Does not go through <see cref="ParseList{T}(string, Func{string, T?})"/>: skipping the
    /// unparseable items would let <c>"1,abc"</c> validate, and the strategy would then silently narrow
    /// the filter to the items that happened to parse, a set the caller never asked for. Empty entries
    /// (<c>"1,,2"</c>) are separators, not items, and are ignored.
    /// </remarks>
    private static bool EveryItemParses<T>(string value, Func<string, T?> parse)
        where T : struct
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var parts = value.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return parts.Length > 0 && parts.All(part => parse(part) is not null);
    }

    /// <summary>
    /// Whether <paramref name="value"/> is exactly two comma-separated segments that both parse.
    /// </summary>
    /// <remarks>
    /// Deliberately does not use <see cref="StringSplitOptions.RemoveEmptyEntries"/> and does not go
    /// through <see cref="ParseList{T}(string, Func{string, T?})"/>: dropping unparseable and empty
    /// segments would let "5,abc,10" and "5,,10" validate as a two-bound range, and the strategies
    /// would then apply the surviving pair as bounds the caller never asked for.
    /// </remarks>
    private static bool HasExactlyTwoBounds<T>(string value, Func<string, T?> parse)
        where T : struct
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var parts = value.Split(Separator, StringSplitOptions.TrimEntries);

        return parts.Length == 2 && parse(parts[0]) is not null && parse(parts[1]) is not null;
    }
}
