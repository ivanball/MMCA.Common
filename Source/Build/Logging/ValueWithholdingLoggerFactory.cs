using System.Collections;
using Microsoft.Extensions.Logging;

namespace MMCA.Common.Logging;

/// <summary>
/// Stands in front of every logger of the host, the framework's own and those of the libraries included, and
/// keeps the values a database quotes in its errors out of every log. A refused duplicate account names the
/// person's email address, and whoever logs the exception writes it down, so no single caller can prevent it.
/// </summary>
/// <remarks>
/// A line passes through as it is unless its exception quotes a value (any level) or, from Warning up, its text
/// does: some callers log why something failed as a string. What is left still says what failed and where.
/// </remarks>
/// <param name="inner">The host's logger factory.</param>
internal sealed class ValueWithholdingLoggerFactory(ILoggerFactory inner) : ILoggerFactory
{
    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new WithholdingLogger(inner.CreateLogger(categoryName));

    /// <inheritdoc />
    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    /// <inheritdoc />
    public void Dispose() => inner.Dispose();

    private sealed class WithholdingLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is null && logLevel < LogLevel.Warning || !inner.IsEnabled(logLevel))
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
                return;
            }

            // A caller that logs a failure often repeats its text beside it, so what the exceptions of the line
            // quote is looked for in its text and its values too.
            var errors = ErrorsOf(state, exception);
            var written = exception is null ? null : ValuesWithheldException.For(exception);
            if (ReferenceEquals(written, exception) && !(logLevel >= LogLevel.Warning && TextNamesValue(state, exception, formatter, errors)))
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
                return;
            }

            // A source-generated line keeps its own form: the logger behind reads the values to redact ([Pii])
            // from it, and its text is composed only after that.
            if (state is LoggerMessageState generated)
            {
                inner.Log(
                    logLevel,
                    eventId,
                    (TState)(object)CopyOf(generated, errors),
                    written,
                    (kept, shown) => DatabaseValueText.Withhold(formatter(kept, shown), errors));
                return;
            }

            var line = new WithheldLine(DatabaseValueText.Withhold(formatter(state, written), errors), ValuesOf(state, errors));
            inner.Log(logLevel, eventId, line, written, static (kept, _) => kept.Text);
        }

        private static List<KeyValuePair<string, string>> ErrorsOf<TState>(TState state, Exception? exception)
        {
            var logged = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.Select(static value => value.Value).OfType<Exception>()
                : [];
            return [.. (exception is null ? logged : logged.Prepend(exception)).SelectMany(ValuesWithheldException.ErrorsOf)];
        }

        private static bool TextNamesValue<TState>(
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter,
            List<KeyValuePair<string, string>> errors)
        {
            var text = formatter(state, exception);
            return !string.Equals(DatabaseValueText.Withhold(text, errors), text, StringComparison.Ordinal)
                || state is IEnumerable<KeyValuePair<string, object?>> values && values.Any(value => !ReferenceEquals(Written(value.Value, errors), value.Value));
        }

        private static List<KeyValuePair<string, object?>> ValuesOf<TState>(TState state, List<KeyValuePair<string, string>> errors) =>
            state is IEnumerable<KeyValuePair<string, object?>> values
                ? [.. values.Select(value => new KeyValuePair<string, object?>(value.Key, Written(value.Value, errors)))]
                : [];

        private static LoggerMessageState CopyOf(LoggerMessageState state, List<KeyValuePair<string, string>> errors)
        {
            var copy = new LoggerMessageState();
            foreach (var (name, value) in state.TagArray.AsSpan(0, state.TagsCount))
            {
                copy.AddTag(name, Written(value, errors));
            }

            foreach (var tag in state.ClassifiedTagArray.AsSpan(0, state.ClassifiedTagsCount))
            {
                copy.AddClassifiedTag(tag.Name, tag.Value, tag.Classifications);
            }

            return copy;
        }

        // The same instance when there is nothing to withhold, which is also how a value is asked about.
        private static object? Written(object? value, List<KeyValuePair<string, string>> errors) => value switch
        {
            string text => TextOf(text, errors),
            Exception exception => ValuesWithheldException.For(exception),
            IReadOnlyCollection<string?> texts when texts.Any(text => !ReferenceEquals(TextOf(text, errors), text)) =>
                texts.Select(text => TextOf(text, errors)).ToArray(),
            _ => value,
        };

        private static string? TextOf(string? text, List<KeyValuePair<string, string>> errors)
        {
            var written = text is null ? null : DatabaseValueText.Withhold(text, errors);
            return string.Equals(written, text, StringComparison.Ordinal) ? text : written;
        }
    }

    /// <summary>What is left of a line, in the form every logging provider reads.</summary>
    private sealed class WithheldLine(string text, List<KeyValuePair<string, object?>> values) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public string Text => text;

        public int Count => values.Count;

        public KeyValuePair<string, object?> this[int index] => values[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => values.GetEnumerator();

        public override string ToString() => text;

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
