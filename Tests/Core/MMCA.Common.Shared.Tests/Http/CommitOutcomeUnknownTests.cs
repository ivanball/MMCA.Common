using System.Net;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;

namespace MMCA.Common.Shared.Tests.Http;

/// <summary>
/// The one classifier for a commit with an unknown outcome (PER-201): the code in a parsed result and
/// the header on a raw response are the two shapes a client meets, and nothing else matches either.
/// </summary>
public sealed class CommitOutcomeUnknownTests
{
    [Fact]
    public void Is_ErrorCarryingTheCode_IsTrue() =>
        CommitOutcomeUnknown.Is(Error.Unexpected(CommitOutcomeUnknown.Code, "Lost the acknowledgement.")).Should().BeTrue();

    [Theory]
    [InlineData("Http.500")]
    [InlineData("transaction.commitoutcomeunknown")]
    public void Is_ErrorWithAnyOtherCode_IsFalse(string code) =>
        CommitOutcomeUnknown.Is(Error.Unexpected(code, "Server error.")).Should().BeFalse("the code compares ordinally");

    [Fact]
    public void Is_FailedResultWithTheCodeAmongItsErrors_IsTrue()
    {
        var result = Result.Failure(
        [
            Error.Unexpected("Http.500", "Server error."),
            Error.Unexpected(CommitOutcomeUnknown.Code, CommitOutcomeUnknown.Message),
        ]);

        CommitOutcomeUnknown.Is(result).Should().BeTrue();
    }

    [Fact]
    public void Is_SuccessOrOtherFailure_IsFalse()
    {
        CommitOutcomeUnknown.Is(Result.Success()).Should().BeFalse();
        CommitOutcomeUnknown.Is(Result.Failure(Error.Unexpected("Http.500", "Server error."))).Should().BeFalse();
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("Unknown")]
    public void Is_ResponseWithTheHeader_IsTrue(string value)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        response.Headers.Add(CommitOutcomeUnknown.HeaderName, value);

        CommitOutcomeUnknown.Is(response).Should().BeTrue();
    }

    [Fact]
    public void Is_ResponseWithoutTheHeaderOrWithAnotherValue_IsFalse()
    {
        using var plain = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        using var other = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        other.Headers.Add(CommitOutcomeUnknown.HeaderName, "committed");

        CommitOutcomeUnknown.Is(plain).Should().BeFalse();
        CommitOutcomeUnknown.Is(other).Should().BeFalse();
    }
}
