using System.Net;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;

namespace MMCA.Common.Shared.Tests.Http;

/// <summary>
/// The one classifier for a repeat whose first attempt is still running: the code in a parsed result
/// and the header on a raw response are the two shapes a client meets, and no other 409 matches.
/// </summary>
public sealed class IdempotentRequestInFlightTests
{
    [Fact]
    public void Is_ErrorCarryingTheCode_IsTrue() =>
        IdempotentRequestInFlight.Is(Error.Conflict(IdempotentRequestInFlight.RequestInFlightCode, "Still running.")).Should().BeTrue();

    [Theory]
    [InlineData("Http.409")]
    [InlineData("Concurrency.PreconditionFailed")]
    [InlineData("idempotency.requestinflight")]
    public void Is_AnyOtherConflict_IsFalse(string code) =>
        IdempotentRequestInFlight.Is(Error.Conflict(code, "Conflict.")).Should().BeFalse("the code compares ordinally");

    [Fact]
    public void Is_Result_LooksThroughItsErrors()
    {
        IdempotentRequestInFlight.Is(Result.Success()).Should().BeFalse();
        IdempotentRequestInFlight.Is(Result.Failure(Error.Conflict("Http.409", "Conflict."))).Should().BeFalse();
        IdempotentRequestInFlight.Is(Result.Failure(
        [
            Error.Conflict("Http.409", "Conflict."),
            Error.Conflict(IdempotentRequestInFlight.RequestInFlightCode, IdempotentRequestInFlight.Message),
        ])).Should().BeTrue();
    }

    [Theory]
    [InlineData("in-flight", true)]
    [InlineData("In-Flight", true)]
    [InlineData("done", false)]
    [InlineData(null, false)]
    public void Is_Response_ReadsTheHeader(string? value, bool expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Conflict);
        if (value is not null)
        {
            response.Headers.Add(IdempotentRequestInFlight.HeaderName, value);
        }

        IdempotentRequestInFlight.Is(response).Should().Be(expected);
    }
}
