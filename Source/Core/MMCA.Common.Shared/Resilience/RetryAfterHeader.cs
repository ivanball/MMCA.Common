using System.Globalization;
using System.Net;

namespace MMCA.Common.Shared.Resilience;

/// <summary>
/// Both ends of the <c>Retry-After</c> contract. The server half turns a retry-after hint into the
/// header value (<c>ApiControllerBase.HandleFailure</c> writes it on a 429 or 503 whose
/// <c>TooManyRequests</c> or <c>Unavailable</c> errors carry <c>Error.RetryAfter</c>); the client
/// half reads it back from a <c>429 Too Many Requests</c> and decides whether a retry is worth
/// waiting for under
/// <see cref="HttpResilienceDefaults.MaxRetryAfterWait"/>. Kept in Shared, on pure BCL types, so the
/// API edge and the UI and Aspire retry policies all apply one rule. The rate-limiter
/// <c>OnRejected</c> callbacks (API, Aspire, UI.Web and Gateway) write the header through
/// <c>RetryAfterRejection</c>, an internal copy of the server half linked into each of them because
/// <c>MMCA.Common.Gateway</c> references no MMCA package, pinned to this one by a test.
/// </summary>
public static class RetryAfterHeader
{
    /// <summary>
    /// Formats a retry-after hint as the <c>Retry-After</c> value: whole seconds, rounded up so a
    /// client never retries before the window has actually moved on, and never negative. Takes a
    /// <see cref="TimeSpan"/> rather than a rate-limit lease because this package (also loaded by
    /// Blazor WebAssembly) does not reference <c>System.Threading.RateLimiting</c>. Its production
    /// caller is <c>ApiControllerBase</c>, passing <c>Error.RetryAfter</c>; the rate-limiter
    /// <c>OnRejected</c> callbacks format the lease's <c>MetadataName.RetryAfter</c> hint through
    /// <c>RetryAfterRejection.Format</c>, the internal copy pinned to this one by a test.
    /// </summary>
    /// <param name="retryAfter">The retry-after hint.</param>
    /// <returns>The header value, in whole seconds.</returns>
    public static string Format(TimeSpan retryAfter)
    {
        var seconds = Math.Max(0d, Math.Ceiling(retryAfter.TotalSeconds));
        return ((long)seconds).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reads the delay a response's <c>Retry-After</c> header asks for, in either form: a delta in
    /// seconds, or an HTTP date measured against <paramref name="timeProvider"/> (a date already past
    /// is a zero delay).
    /// </summary>
    /// <param name="response">The response to read.</param>
    /// <param name="timeProvider">The clock a date-form header is measured against.</param>
    /// <param name="delay">The requested delay, when the header is present.</param>
    /// <returns><see langword="true"/> when the response carries a usable <c>Retry-After</c>.</returns>
    public static bool TryGetDelay(HttpResponseMessage response, TimeProvider timeProvider, out TimeSpan delay)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            delay = delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
            return true;
        }

        if (header?.Date is { } date)
        {
            var remaining = date - timeProvider.GetUtcNow();
            delay = remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
            return true;
        }

        delay = TimeSpan.Zero;
        return false;
    }

    /// <summary>
    /// Decides whether a response is a <c>429</c> whose <c>Retry-After</c> asks for longer than
    /// <see cref="HttpResilienceDefaults.MaxRetryAfterWait"/>. Such a response is not worth retrying:
    /// the caller sees the refusal at once instead of a connection held open for the rest of the
    /// window. A 429 without the header, or with one at or under the budget, is not over budget.
    /// </summary>
    /// <param name="response">The response to classify; <see langword="null"/> (an exception outcome) is never over budget.</param>
    /// <param name="timeProvider">The clock a date-form header is measured against.</param>
    /// <returns><see langword="true"/> when the 429 asks for a wait longer than the budget.</returns>
    public static bool ExceedsRetryBudget(HttpResponseMessage? response, TimeProvider timeProvider) =>
        response is { StatusCode: HttpStatusCode.TooManyRequests }
        && TryGetDelay(response, timeProvider, out var delay)
        && delay > HttpResilienceDefaults.MaxRetryAfterWait;
}
