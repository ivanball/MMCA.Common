using AwesomeAssertions;
using MMCA.Common.Infrastructure.Diagnostics;

namespace MMCA.Common.Infrastructure.Tests.Diagnostics;

/// <summary>
/// Tests for <see cref="TransportFailure"/>, the one transport-failure classification the AWS, Azure
/// and GCP adapters share: an unwrapped connect, read or timeout failure is reported as a failure,
/// anything else propagates, and once the caller has cancelled nothing is a transport failure.
/// </summary>
public sealed class TransportFailureTests
{
    public static TheoryData<string> TransportFailures => new() { "http", "io", "timeout", "client timeout", "unrequested cancellation" };

    private static Exception Make(string failure) => failure switch
    {
        "http" => new HttpRequestException("connection refused"),
        "io" => new IOException("The response ended prematurely"),
        "timeout" => new TimeoutException("The operation has timed out"),
        "client timeout" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException()),
        _ => new OperationCanceledException("not requested by the caller"),
    };

    [Theory]
    [MemberData(nameof(TransportFailures))]
    public void IsTransient_ATransportFailureTheCallerDidNotCancel_IsTransient(string failure) =>
        TransportFailure.IsTransient(Make(failure), CancellationToken.None).Should().BeTrue();

    [Theory]
    [MemberData(nameof(TransportFailures))]
    public void IsTransient_AfterTheCallerCancelled_NothingIsTransient(string failure)
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        TransportFailure.IsTransient(Make(failure), cts.Token).Should().BeFalse(
            "the caller's own cancellation always wins, whatever the aborted call threw");
    }

    [Fact]
    public void IsTransient_AnyOtherException_IsNot() =>
        TransportFailure.IsTransient(new InvalidOperationException("bug"), CancellationToken.None).Should().BeFalse();
}
