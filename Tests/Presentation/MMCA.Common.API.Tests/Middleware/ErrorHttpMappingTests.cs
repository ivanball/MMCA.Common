using AwesomeAssertions;
using MMCA.Common.API.Middleware;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;

namespace MMCA.Common.API.Tests.Middleware;

/// <summary>
/// Exhaustiveness pin for the hand-kept <see cref="ErrorType"/> to HTTP status map: every enum value
/// must have an explicit entry, so a newly added <see cref="ErrorType"/> fails here instead of
/// silently answering with the 400 fallback of <c>GetStatusCode</c>.
/// </summary>
public sealed class ErrorHttpMappingTests
{
    public static TheoryData<ErrorType> AllErrorTypes => [.. Enum.GetValues<ErrorType>()];

    [Theory]
    [MemberData(nameof(AllErrorTypes))]
    public void EveryErrorType_HasAnExplicitHttpStatusEntry(ErrorType errorType) =>
        ErrorHttpMapping.ErrorTypeToStatusCode.Should().ContainKey(
            errorType,
            "an unmapped ErrorType would fall back to 400 without anyone choosing that status");

    // The one owner of the ErrorType-to-status matrix: ApiControllerBase and
    // UnhandledResultFailureFilter both delegate here and keep only a smoke case each.
    // A lockout (too many failed attempts) is a throttle, not a failed authentication, hence 429.
    [Theory]
    [InlineData(ErrorType.Validation, 400)]
    [InlineData(ErrorType.Invariant, 400)]
    [InlineData(ErrorType.NotFound, 404)]
    [InlineData(ErrorType.Conflict, 409)]
    [InlineData(ErrorType.Unauthorized, 401)]
    [InlineData(ErrorType.Forbidden, 403)]
    [InlineData(ErrorType.UnprocessableEntity, 422)]
    [InlineData(ErrorType.Unexpected, 500)]
    [InlineData(ErrorType.TooManyRequests, 429)]
    [InlineData(ErrorType.Unavailable, 503)]
    public void GetStatusCode_MapsEachErrorTypeToItsHttpStatus(ErrorType errorType, int expectedStatus) =>
        ErrorHttpMapping.GetStatusCode(errorType).Should().Be(expectedStatus);

    // AUTH-202: the client-side reverse map (ProblemDetailsResultReader, in Shared) is hand-kept too,
    // so a status added or moved here without its reverse entry fails now. Invariant is the one type
    // the reverse cannot recover: it shares 400 with Validation, which is what 400 reads back as.
    public static TheoryData<ErrorType> ReversibleErrorTypes =>
        [.. Enum.GetValues<ErrorType>().Where(type => type != ErrorType.Invariant)];

    [Theory]
    [MemberData(nameof(ReversibleErrorTypes))]
    public void EveryReversibleErrorType_RoundTripsThroughTheClientReverseMap(ErrorType errorType) =>
        ProblemDetailsResultReader.FromHttpStatusCode(ErrorHttpMapping.ErrorTypeToStatusCode[errorType])
            .Should().Be(errorType, "the client must read a status back as the error type that produced it");

    [Fact]
    public void Invariant_SharesValidationsStatus_AndReadsBackAsValidation() =>
        ProblemDetailsResultReader.FromHttpStatusCode(ErrorHttpMapping.ErrorTypeToStatusCode[ErrorType.Invariant])
            .Should().Be(ErrorType.Validation);
}
