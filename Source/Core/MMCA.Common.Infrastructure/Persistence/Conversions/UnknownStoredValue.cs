namespace MMCA.Common.Infrastructure.Persistence.Conversions;

/// <summary>
/// The one read-leg failure for a value converter that rebuilds a closed set (a smart enumeration
/// member, a currency) from a stored column: a NON-EMPTY stored value no member declares throws
/// here, naming the type and the value, instead of materializing a <see langword="null"/> that
/// surfaces later as a <see cref="NullReferenceException"/> far from the read or as a silently
/// wrong aggregate.
/// </summary>
/// <remarks>
/// A converter body is an expression tree, which cannot hold a <see langword="throw"/> expression, so each read
/// leg calls this method on the right of a <c>??</c> instead. Only a value written outside EF reaches
/// it (a manual script, a data fix, a member removed from the type after rows were written): every
/// value the write leg produces round-trips. Matches the JSON converters, which also throw on an
/// unknown value.
/// </remarks>
internal static class UnknownStoredValue
{
    /// <summary>Throws the read-leg failure for <paramref name="storedValue"/>.</summary>
    /// <typeparam name="T">The type the column was being read into.</typeparam>
    /// <param name="storedValue">The stored value no member declares.</param>
    /// <returns>Never returns; typed so a read leg can use it on the right of <c>??</c>.</returns>
    /// <exception cref="InvalidOperationException">Always.</exception>
    internal static T Throw<T>(object storedValue) =>
        throw new InvalidOperationException(
            $"The stored value '{storedValue}' does not match any {typeof(T).Name}. The column holds a value "
            + "the write leg cannot produce (written outside EF, or a member removed after rows were written); "
            + "fix the row or restore the member.");
}
