namespace MMCA.Common.Infrastructure.Diagnostics;

/// <summary>
/// The one classification of a cloud SDK call that failed before the service answered, shared by the
/// cloud adapter packages (MMCA.Common.Aws, MMCA.Common.Azure, MMCA.Common.Gcp, granted through
/// <c>InternalsVisibleTo</c>) so every adapter maps the same exception to the same outcome.
/// </summary>
/// <remarks>
/// A connect or DNS failure, a dropped connection, or a timeout after the client's own retries
/// (surfaced as a <see cref="TimeoutException"/> or as an <see cref="OperationCanceledException"/> the
/// caller did not request). The SDKs let these escape unwrapped, so an adapter handles them like a
/// service failure (a failed <c>Result</c>, a counted push failure). The caller's own cancellation is
/// never one: once it is requested, every exception keeps propagating, whatever the aborted call
/// threw, so the same cancelled request propagates on every adapter instead of turning into a failed
/// result on some of them.
/// </remarks>
internal static class TransportFailure
{
    /// <summary>Whether <paramref name="exception"/> is a transient transport failure, not the caller's own cancellation.</summary>
    /// <param name="exception">The exception the SDK call threw.</param>
    /// <param name="cancellationToken">The caller's token; once it is cancelled, nothing is a transport failure.</param>
    /// <returns><see langword="true"/> when the adapter should report the failure rather than let it propagate.</returns>
    internal static bool IsTransient(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && exception is HttpRequestException or IOException or TimeoutException or OperationCanceledException;
}
