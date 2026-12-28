using System.Buffers;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace MMCA.Common.Logging;

/// <summary>
/// The places where a database quotes a stored or submitted value in the text of an error: the key of a
/// refused duplicate, a value that did not fit or did not convert, the row that failed a constraint. A
/// duplicate account is refused with the person's email address in it.
/// </summary>
/// <remarks>
/// Recognized by phrase (SQL Server and PostgreSQL in English, the only text there is once an error was
/// flattened to a string), and for a <see cref="SqlException"/> also by error number, which holds for a
/// server that answers in another language and for a value with a line break in it. SQLite names columns
/// and never values. PostgreSQL adds its detail only when the connection asks for it
/// (<c>Include Error Detail</c>).
/// </remarks>
internal static class DatabaseValueText
{
    /// <summary>What stands in place of a value.</summary>
    internal const string Withheld = "(withheld)";

    private const int DuplicateInIndex = 2601;
    private const int DuplicateInConstraint = 2627;
    private const int DuplicateWhileIndexing = 1505;
    private const int ValueTruncated = 2628;
    private const int ValueNotConverted = 245;

    // The value of error 2628 is the third quoted name of its text, after the table and the column. A text
    // with fewer quotes loses everything from its first one: too much withheld, never too little.
    private const int QuotesBeforeTruncatedValue = 4;

    // The cheap question asked of every line before the expression below runs at all.
    private static readonly SearchValues<string> Hints = SearchValues.Create(
        ["duplicate key value is ", "Truncated value: ", "converting the ", "Failing row contains ", "invalid input syntax for type ", ")=("],
        StringComparison.OrdinalIgnoreCase);

    // Without backtracking, so a hostile text costs time in proportion to its length. A value runs to the
    // end of its line: it can hold brackets and quotes of its own, so nothing nearer is a safe end.
#pragma warning disable MA0110 // The source generator does not support NonBacktracking and would build this same instance.
    private static readonly Regex Values = new(
        @"(?<kept>duplicate key value is |Failing row contains |\bKey \([^\r\n]*?\)=)\([^\r\n]*"
        + @"|(?<kept>Truncated value: )'[^\r\n]*"
        + @"|(?<kept>invalid input syntax for type [^\r\n""]*: )""[^\r\n]*"
        + @"|(?<kept>converting the [^\r\n']* value )'[^\r\n]*'(?<rest> to data type)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.NonBacktracking);
#pragma warning restore MA0110

    /// <summary>Whether a text quotes a value.</summary>
    /// <param name="text">The text.</param>
    /// <returns><see langword="true"/> when <see cref="Withhold(string)"/> would change it.</returns>
    internal static bool NamesValue(string? text) =>
        text is not null && !string.Equals(Withhold(text), text, StringComparison.Ordinal);

    /// <summary>
    /// Replaces the values these errors quote, wherever their text was repeated, and then every other one.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="errors">What <see cref="WithheldErrors"/> found.</param>
    /// <returns>The text without the values.</returns>
    internal static string Withhold(string text, IReadOnlyCollection<KeyValuePair<string, string>> errors) =>
        Withhold(errors.Aggregate(
            text,
            static (current, error) => current.Replace(error.Key, error.Value, StringComparison.Ordinal)));

    /// <summary>Replaces each quoted value, up to the end of its line. Everything else stays.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text without the values.</returns>
    internal static string Withhold(string text) =>
        text.AsSpan().ContainsAny(Hints) ? Values.Replace(text, "${kept}" + Withheld + "${rest}") : text;

    /// <summary>The errors of a SQL Server failure that quote a value, each with the text that may be written instead.</summary>
    /// <param name="exception">One exception of a chain.</param>
    /// <returns>The original and the replacement text of each; none for every other exception.</returns>
    internal static IEnumerable<KeyValuePair<string, string>> WithheldErrors(Exception exception)
    {
        if (exception is not SqlException refused)
        {
            yield break;
        }

        foreach (SqlError error in refused.Errors)
        {
            var withheld = WithholdByNumber(error.Number, error.Message);
            if (!string.Equals(withheld, error.Message, StringComparison.Ordinal))
            {
                yield return new(error.Message, withheld);
            }
        }
    }

    private static string WithholdByNumber(int number, string message) => number switch
    {
        DuplicateInIndex or DuplicateInConstraint or DuplicateWhileIndexing =>
            WithholdBetween(message, message.IndexOf('(', StringComparison.Ordinal), message.Length),
        ValueTruncated =>
            WithholdBetween(message, IndexOfQuote(message, QuotesBeforeTruncatedValue), message.Length),
        ValueNotConverted =>
            WithholdBetween(message, message.IndexOf('\'', StringComparison.Ordinal), message.AsSpan().LastIndexOf('\'') + 1),
        _ => message,
    };

    private static string WithholdBetween(string message, int start, int end) =>
        start < 0 || end <= start ? message : string.Concat(message.AsSpan(0, start), Withheld, message.AsSpan(end));

    private static int IndexOfQuote(string message, int skipped)
    {
        List<int> quotes = [.. message.Index().Where(static character => character.Item == '\'').Select(static character => character.Index)];
        return quotes.Count > skipped ? quotes[skipped] : quotes.FirstOrDefault(-1);
    }
}
