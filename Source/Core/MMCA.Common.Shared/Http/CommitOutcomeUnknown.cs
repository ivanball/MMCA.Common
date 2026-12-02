using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Shared.Http;

/// <summary>
/// The wire contract for a write whose commit failed with an UNKNOWN outcome: the database may have
/// made it durable and lost only the acknowledgement. The server answers such a request with a 500
/// whose Problem Details <c>errors</c> array carries <see cref="Code"/> and whose response
/// carries <see cref="HeaderName"/>: <see cref="HeaderValue"/>; the client classifies it with
/// <see cref="Is(Error)"/> (a parsed result) or <see cref="Is(HttpResponseMessage)"/> (a raw response).
/// </summary>
/// <remarks>
/// <para>
/// The one rule the code exists to carry: <b>never resend such a write automatically.</b> The
/// idempotency filter stores a record only for a 2xx, so a resend under the same
/// <c>Idempotency-Key</c> re-executes the handler, and against a commit that did land that
/// duplicates the write. Common's own clients honor it: the UI retry policy does not retry the
/// response, and the offline write queue settles the write instead of keeping it for another
/// attempt. Recovery is to read the resource back and decide, or to surface the error.
/// </para>
/// <para>
/// Lives in Shared because the API (which writes it) and the UI (which reads it) have no reference
/// to one another, the same reason as <see cref="IdempotencyHeaders"/>. The header is what a
/// synchronous retry predicate can read without consuming the body; the code in the body is what a
/// parsed <see cref="Result"/> carries.
/// </para>
/// </remarks>
public static class CommitOutcomeUnknown
{
    /// <summary>The error code the Problem Details <c>errors</c> array carries.</summary>
    public const string Code = "Transaction.CommitOutcomeUnknown";

    /// <summary>The response header that marks the outcome as unknown without reading the body.</summary>
    public const string HeaderName = "X-Commit-Outcome";

    /// <summary>The value of <see cref="HeaderName"/> for an unknown outcome.</summary>
    public const string HeaderValue = "unknown";

    /// <summary>The message the server reports with <see cref="Code"/>.</summary>
    public const string Message =
        "The change may or may not have been saved: the commit failed after it was sent. "
        + "Check the current state before trying again.";

    /// <summary>Whether <paramref name="error"/> reports a commit with an unknown outcome.</summary>
    /// <param name="error">The error to classify.</param>
    /// <returns><see langword="true"/> when the error carries <see cref="Code"/>.</returns>
    public static bool Is(Error error) =>
        error is not null && string.Equals(error.Code, Code, StringComparison.Ordinal);

    /// <summary>Whether any error of <paramref name="result"/> reports a commit with an unknown outcome.</summary>
    /// <param name="result">The result to classify.</param>
    /// <returns><see langword="true"/> when the result failed with <see cref="Code"/>.</returns>
    public static bool Is(Result result) =>
        result is not null && result.IsFailure && result.Errors.Any(Is);

    /// <summary>Whether <paramref name="response"/> answers a commit with an unknown outcome.</summary>
    /// <param name="response">The response to classify.</param>
    /// <returns><see langword="true"/> when the response carries <see cref="HeaderName"/>: <see cref="HeaderValue"/>.</returns>
    public static bool Is(HttpResponseMessage response) =>
        response is not null
        && response.Headers.TryGetValues(HeaderName, out var values)
        && values.Any(value => string.Equals(value, HeaderValue, StringComparison.OrdinalIgnoreCase));
}
