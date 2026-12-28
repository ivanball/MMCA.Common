namespace MMCA.Common.Logging;

/// <summary>
/// Stands in a log for an exception whose text quotes a value of the database. It says everything else the
/// exception says: every type in the chain, the messages with the index and constraint names, and the stack
/// traces. It is only written down, never thrown.
/// </summary>
#pragma warning disable CA1032, CA1064, RCS1194, S3871, S3925 // Never thrown or caught: it is a value handed to the logging providers, made in one place.
internal sealed class ValuesWithheldException : Exception
#pragma warning restore CA1032, CA1064, RCS1194, S3871, S3925
{
    private readonly string _text;

    private ValuesWithheldException(string message, string text, Exception original)
        : base(message)
    {
        _text = text;
        StackTrace = original.StackTrace;
        HResult = original.HResult;
        Source = original.Source;
    }

    /// <inheritdoc />
    public override string? StackTrace { get; }

    /// <inheritdoc />
    public override string ToString() => _text;

    /// <summary>The exception a log may write.</summary>
    /// <param name="exception">The exception that was logged.</param>
    /// <returns>The same instance when nothing in it quotes a value; otherwise its stand-in.</returns>
    internal static Exception For(Exception exception)
    {
        var chain = ChainOf(exception).ToList();
        var errors = ErrorsOf(exception);
        if (errors.Count == 0 && !chain.Exists(one => DatabaseValueText.NamesValue(one.Message)))
        {
            return exception;
        }

        // Each message on its own: a value runs to the end of its line, and would take the next message with it.
        var messages = chain.Select(one => $"{one.GetType().Name}: {DatabaseValueText.Withhold(one.Message, errors)}");
        return new ValuesWithheldException(
            string.Join(" ---> ", messages),
            DatabaseValueText.Withhold(exception.ToString(), errors),
            exception);
    }

    /// <summary>The errors anywhere in the exception that quote a value (<see cref="DatabaseValueText.WithheldErrors"/>).</summary>
    /// <param name="exception">The exception that was logged.</param>
    /// <returns>The original and the replacement text of each.</returns>
    internal static List<KeyValuePair<string, string>> ErrorsOf(Exception exception) =>
        [.. ChainOf(exception).SelectMany(DatabaseValueText.WithheldErrors)];

    private static IEnumerable<Exception> ChainOf(Exception exception)
    {
        if (exception is AggregateException several)
        {
            return several.InnerExceptions.SelectMany(ChainOf).Prepend(exception);
        }

        return exception.InnerException is { } single ? ChainOf(single).Prepend(exception) : [exception];
    }
}
