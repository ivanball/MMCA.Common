using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace MMCA.Common.Infrastructure.Tests.Logging;

/// <summary>
/// A logging provider that keeps every line exactly as it arrives, by reference: the state object, the
/// exception and the formatter, next to the rendered message. A test registers it like any app
/// registers a provider, so what it holds is what a console, a file or a telemetry exporter would get.
/// </summary>
internal sealed class LogCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<CapturedLine> _lines = new();
    private readonly ConcurrentQueue<object> _scopes = new();

    /// <summary>Gets the lines in the order they were written.</summary>
    public IReadOnlyList<CapturedLine> Lines => [.. _lines];

    /// <summary>Gets the states of the scopes begun so far.</summary>
    public IReadOnlyList<object> Scopes => [.. _scopes];

    /// <summary>Gets a value indicating whether the provider was disposed.</summary>
    public bool IsDisposed { get; private set; }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName);

    /// <inheritdoc />
    public void Dispose() => IsDisposed = true;

    private sealed class CaptureLogger(LogCapture capture, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            capture._scopes.Enqueue(state);
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            capture._lines.Enqueue(new CapturedLine(
                categoryName, logLevel, eventId, state, exception, formatter, formatter(state, exception)));
    }
}

/// <summary>One captured line.</summary>
/// <param name="Category">The logger's category.</param>
/// <param name="Level">The level.</param>
/// <param name="EventId">The event id.</param>
/// <param name="State">The state object the provider was handed.</param>
/// <param name="Exception">The exception the provider was handed.</param>
/// <param name="Formatter">The formatter the provider was handed.</param>
/// <param name="Message">The rendered message.</param>
internal sealed record CapturedLine(
    string Category,
    LogLevel Level,
    EventId EventId,
    object? State,
    Exception? Exception,
    Delegate Formatter,
    string Message)
{
    /// <summary>Gets the structured values of the line, in order.</summary>
    public IReadOnlyList<KeyValuePair<string, object?>> Values =>
        State is IEnumerable<KeyValuePair<string, object?>> pairs ? [.. pairs] : [];

    /// <summary>The value under <paramref name="key"/>.</summary>
    /// <param name="key">The placeholder's name.</param>
    /// <returns>The value.</returns>
    public object? Value(string key) =>
        Values.Single(pair => string.Equals(pair.Key, key, StringComparison.Ordinal)).Value;

    /// <summary>
    /// Everything a provider could write from this line: the message, the state and each of its values,
    /// and every text the exception, its inner exceptions and their data give away.
    /// </summary>
    /// <returns>The texts.</returns>
    public IReadOnlyList<string> Texts()
    {
        List<string?> texts = [Message, Text(State), .. TextsOf(Exception)];
        foreach (var (key, value) in Values)
        {
            texts.Add(key);
            texts.Add(Text(value));
            texts.AddRange(TextsOf(value as Exception));
        }

        return [.. texts.OfType<string>()];
    }

    /// <summary>Every text an exception gives away.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The texts.</returns>
    public static IReadOnlyList<string> TextsOf(Exception? exception)
    {
        List<string?> texts = [];
        for (var current = exception; current is not null; current = current.InnerException)
        {
            texts.Add(current.ToString());
            texts.Add(current.Message);
            foreach (DictionaryEntry entry in current.Data)
            {
                texts.Add(Text(entry.Value));
            }
        }

        return [.. texts.OfType<string>()];
    }

    private static string? Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture);
}
