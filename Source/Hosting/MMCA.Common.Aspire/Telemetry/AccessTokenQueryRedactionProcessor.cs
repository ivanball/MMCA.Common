using System.Diagnostics;
using System.Text;
using OpenTelemetry;

namespace MMCA.Common.Aspire.Telemetry;

/// <summary>
/// Replaces the value of every <c>access_token</c> query parameter with <c>REDACTED</c> in the URL
/// tags of a finished activity (<c>url.query</c>, <c>url.full</c>, <c>http.target</c> and
/// <c>http.url</c>), so a bearer a SignalR WebSocket client sends in the query string is never
/// exported by the ASP.NET Core or HttpClient tracing instrumentation. The request itself is
/// untouched: the hub still authenticates from the query string.
/// </summary>
/// <remarks>
/// Registered before the exporters, like the other filter processors, so its <c>OnEnd</c> rewrites
/// the tags before any batch export processor reads them.
/// </remarks>
internal sealed class AccessTokenQueryRedactionProcessor : BaseProcessor<Activity>
{
    /// <summary>The replacement written in place of a redacted value.</summary>
    internal const string RedactedValue = "REDACTED";

    private const string AccessTokenParameterName = "access_token";

    /// <summary>The URL tags the tracing instrumentation of each semantic-convention version writes.</summary>
    private static readonly string[] UrlTagNames = ["url.query", "url.full", "http.target", "http.url"];

    /// <inheritdoc />
    public override void OnEnd(Activity data)
    {
        if (data is null)
        {
            // Never throw from a telemetry callback.
            return;
        }

        foreach (var tagName in UrlTagNames)
        {
            if (data.GetTagItem(tagName) is string value)
            {
                var redacted = Redact(value);
                if (!ReferenceEquals(redacted, value))
                {
                    data.SetTag(tagName, redacted);
                }
            }
        }
    }

    /// <summary>
    /// Returns <paramref name="value"/> with the value of every <c>access_token</c> query parameter
    /// (matched case-insensitively) replaced by <see cref="RedactedValue"/>, or the same instance when
    /// it carries none. Accepts a full URL, a path with a query, or a bare query with or without its
    /// leading <c>?</c>; a fragment is left as it is.
    /// </summary>
    /// <param name="value">The tag value.</param>
    /// <returns>The redacted value.</returns>
    internal static string Redact(string value)
    {
        if (value.IndexOf(AccessTokenParameterName, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return value;
        }

        // The query starts after the first '?', or at the start of a bare query (url.query carries
        // no '?' in the current semantic conventions), and ends at the fragment, if any.
        var queryMark = value.IndexOf('?', StringComparison.Ordinal);
        var queryStart = queryMark >= 0 ? queryMark + 1 : 0;
        var fragmentMark = value.AsSpan(queryStart).IndexOf('#');
        var queryEnd = fragmentMark >= 0 ? queryStart + fragmentMark : value.Length;

        var redactedQuery = RedactQuery(value.AsSpan(queryStart, queryEnd - queryStart));

        return redactedQuery is null
            ? value
            : string.Concat(value.AsSpan(0, queryStart), redactedQuery.AsSpan(), value.AsSpan(queryEnd));
    }

    /// <summary>
    /// Rewrites the <c>access_token</c> values of one query string (no leading <c>?</c>, no fragment).
    /// </summary>
    /// <param name="query">The query string.</param>
    /// <returns>The rewritten query, or <see langword="null"/> when no parameter was rewritten.</returns>
    private static string? RedactQuery(ReadOnlySpan<char> query)
    {
        var builder = new StringBuilder(query.Length);
        var changed = false;
        var remaining = query;

        while (true)
        {
            var separator = remaining.IndexOf('&');
            var pair = separator >= 0 ? remaining[..separator] : remaining;
            var equals = pair.IndexOf('=');

            if (equals >= 0 && pair[..equals].Equals(AccessTokenParameterName, StringComparison.OrdinalIgnoreCase))
            {
                builder.Append(pair[..(equals + 1)]).Append(RedactedValue);
                changed = true;
            }
            else
            {
                builder.Append(pair);
            }

            if (separator < 0)
            {
                return changed ? builder.ToString() : null;
            }

            builder.Append('&');
            remaining = remaining[(separator + 1)..];
        }
    }
}
