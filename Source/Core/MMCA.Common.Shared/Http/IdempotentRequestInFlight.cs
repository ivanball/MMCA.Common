using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Shared.Http;

/// <summary>
/// The wire contract for a repeat of an idempotent write whose first attempt is still running. The
/// server ran nothing for the repeat and has no response to replay yet, so it answers a 409 whose
/// Problem Details <c>errors</c> array carries <see cref="RequestInFlightCode"/> and whose response carries
/// <see cref="HeaderName"/>: <see cref="HeaderValue"/>. The client classifies it with
/// <see cref="Is(Error)"/> (a parsed result) or <see cref="Is(HttpResponseMessage)"/> (a raw response).
/// </summary>
/// <remarks>
/// <para>
/// The one rule the code exists to carry: <b>this 409 is not a final answer.</b> Send the same
/// request again under the same <c>Idempotency-Key</c>, and the server either replays the first
/// attempt's response or, when that attempt failed, runs the write. Every other 409 is a real
/// conflict that a resend cannot settle. Common's own clients honor it: the UI retry policy retries
/// the response, and the offline write queue keeps the write for its next pass.
/// </para>
/// <para>
/// Lives in Shared, with a code and a header, for the reasons given on
/// <see cref="CommitOutcomeUnknown"/>.
/// </para>
/// </remarks>
public static class IdempotentRequestInFlight
{
    /// <summary>The error code the Problem Details <c>errors</c> array carries.</summary>
    public const string RequestInFlightCode = "Idempotency.RequestInFlight";

    /// <summary>The response header that marks the repeat without reading the body.</summary>
    public const string HeaderName = "X-Idempotency-Status";

    /// <summary>The value of <see cref="HeaderName"/> while the first attempt is still running.</summary>
    public const string HeaderValue = "in-flight";

    /// <summary>The message the server reports with <see cref="RequestInFlightCode"/>.</summary>
    public const string Message =
        "This request is still being processed. Wait a moment and try again.";

    /// <summary>Whether <paramref name="error"/> reports a repeat whose first attempt is still running.</summary>
    /// <param name="error">The error to classify.</param>
    /// <returns><see langword="true"/> when the error carries <see cref="RequestInFlightCode"/>.</returns>
    public static bool Is(Error error) =>
        error is not null && string.Equals(error.Code, RequestInFlightCode, StringComparison.Ordinal);

    /// <summary>Whether any error of <paramref name="result"/> reports a repeat whose first attempt is still running.</summary>
    /// <param name="result">The result to classify.</param>
    /// <returns><see langword="true"/> when the result failed with <see cref="RequestInFlightCode"/>.</returns>
    public static bool Is(Result result) =>
        result is not null && result.IsFailure && result.Errors.Any(Is);

    /// <summary>Whether <paramref name="response"/> answers a repeat whose first attempt is still running.</summary>
    /// <param name="response">The response to classify.</param>
    /// <returns><see langword="true"/> when the response carries <see cref="HeaderName"/>: <see cref="HeaderValue"/>.</returns>
    public static bool Is(HttpResponseMessage response) =>
        response is not null
        && response.Headers.TryGetValues(HeaderName, out var values)
        && values.Any(value => string.Equals(value, HeaderValue, StringComparison.OrdinalIgnoreCase));
}
