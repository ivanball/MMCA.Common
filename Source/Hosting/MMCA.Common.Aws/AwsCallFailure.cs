using Amazon.Runtime;
using MMCA.Common.Infrastructure.Diagnostics;

namespace MMCA.Common.Aws;

/// <summary>
/// The one classification of a failed AWS SDK call that an adapter promising a <c>Result</c> reports
/// instead of throwing: a service error (<see cref="AmazonServiceException"/>), a client-side failure
/// that never reached the service (<see cref="AmazonClientException"/>, which is what a credential
/// chain that cannot resolve throws), and a transport failure (<see cref="TransportFailure"/>).
/// </summary>
/// <remarks>
/// The caller's own cancellation is never one: once it is requested, a client-side or transport
/// exception keeps propagating, as <see cref="TransportFailure"/> rules for every adapter. A service
/// error is reported either way, because the service answered.
/// </remarks>
internal static class AwsCallFailure
{
    /// <summary>Whether <paramref name="exception"/> is a failure the adapter reports as a failed result.</summary>
    /// <param name="exception">The exception the SDK call threw.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns><see langword="true"/> when the adapter should report the failure rather than let it propagate.</returns>
    internal static bool IsReported(Exception exception, CancellationToken cancellationToken) =>
        exception is AmazonServiceException
        || exception is AmazonClientException && !cancellationToken.IsCancellationRequested
        || TransportFailure.IsTransient(exception, cancellationToken);
}
