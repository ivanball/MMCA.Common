using AwesomeAssertions;
using Grpc.Core;
using MMCA.Common.Shared.Abstractions;
using Xunit;

namespace MMCA.Common.Grpc.Tests;

/// <summary>
/// The decoder half of the shipped trailer contract: <c>Metadata.ToErrors()</c> and
/// <c>RpcException.ToResult()</c> read back exactly what <c>ToRpcException</c> wrote, so a
/// <see cref="Result"/> failure survives a gRPC hop unchanged. A transport fault that carries no
/// structured trailers still reaches the caller as a failure rather than an exception.
/// </summary>
public sealed class ResultGrpcExtensionsDecoderTests
{
    // ── Round trip: encode then decode reproduces the original errors ──
    [Fact]
    public void ToErrors_AfterToRpcException_ReproducesEveryErrorExactly()
    {
        // Arrange
        IReadOnlyList<Error> original =
        [
            Error.Conflict("Test.Conflict", "Already exists", source: "TestService", target: "Name"),
            Error.Validation("Test.Validation", "Bad input"),
            Error.Unexpected("Test.Unexpected", "Boom", source: "Inner"),
        ];

        // Act
        var encoded = original.ToRpcException();
        IReadOnlyList<Error> decoded = encoded.Trailers.ToErrors();

        // Assert
        decoded.Should().BeEquivalentTo(original, options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData(ErrorType.Validation)]
    [InlineData(ErrorType.Invariant)]
    [InlineData(ErrorType.NotFound)]
    [InlineData(ErrorType.Conflict)]
    [InlineData(ErrorType.Unauthorized)]
    [InlineData(ErrorType.Forbidden)]
    [InlineData(ErrorType.UnprocessableEntity)]
    [InlineData(ErrorType.Unexpected)]
    [InlineData(ErrorType.TooManyRequests)]
    [InlineData(ErrorType.Unavailable)]
    public void ToErrors_RoundTripsEveryErrorType(ErrorType errorType)
    {
        // Arrange
        IReadOnlyList<Error> original = [new Error("Test.Code", "Test message", errorType, "Source", "Target")];

        // Act
        IReadOnlyList<Error> decoded = original.ToRpcException().Trailers.ToErrors();

        // Assert
        decoded.Should().ContainSingle();
        decoded[0].Type.Should().Be(errorType);
        decoded[0].Code.Should().Be("Test.Code");
        decoded[0].Message.Should().Be("Test message");
        decoded[0].Source.Should().Be("Source");
        decoded[0].Target.Should().Be("Target");
    }

    [Fact]
    public void ToErrors_WhenSourceAndTargetWereAbsent_DecodesThemAsNull()
    {
        // Arrange: the encoder omits an empty source/target entirely
        IReadOnlyList<Error> original = [Error.NotFoundError("Test.NotFound", "Item not found")];

        // Act
        IReadOnlyList<Error> decoded = original.ToRpcException().Trailers.ToErrors();

        // Assert
        decoded[0].Source.Should().BeNull();
        decoded[0].Target.Should().BeNull();
    }

    // ── Decoding trailers directly ──
    [Fact]
    public void ToErrors_WithNoTrailers_ReturnsEmpty() =>
        new Metadata().ToErrors().Should().BeEmpty();

    [Fact]
    public void ToErrors_WithNullTrailers_ReturnsEmpty()
    {
        // Arrange
        Metadata? trailers = null;

        // Act + Assert
        trailers.ToErrors().Should().BeEmpty();
    }

    [Fact]
    public void ToErrors_StopsAtTheFirstMissingIndex()
    {
        // Arrange: index 0 present, index 1 skipped, index 2 present but unreachable
        var trailers = new Metadata
        {
            { "error-0-code", "First.Code" },
            { "error-0-message", "First message" },
            { "error-0-type", "Validation" },
            { "error-2-code", "Third.Code" },
            { "error-2-message", "Third message" },
            { "error-2-type", "Validation" },
        };

        // Act
        IReadOnlyList<Error> decoded = trailers.ToErrors();

        // Assert
        decoded.Should().ContainSingle("the encoder writes contiguous indices, so a gap ends the sequence");
        decoded[0].Code.Should().Be("First.Code");
    }

    [Fact]
    public void ToErrors_WithMissingMessage_DecodesTheEmptyString()
    {
        // Arrange
        var trailers = new Metadata
        {
            { "error-0-code", "Test.Code" },
            { "error-0-type", "Validation" },
        };

        // Act
        IReadOnlyList<Error> decoded = trailers.ToErrors();

        // Assert
        decoded[0].Message.Should().BeEmpty();
    }

    [Theory]
    [InlineData("notAType")]
    [InlineData("validation")]
    public void ToErrors_WithUnrecognizedType_FallsBackToUnexpected(string typeText)
    {
        // Arrange: the wire form is the exact enum member name, matched case-sensitively
        var trailers = new Metadata
        {
            { "error-0-code", "Test.Code" },
            { "error-0-message", "Test message" },
            { "error-0-type", typeText },
        };

        // Act
        IReadOnlyList<Error> decoded = trailers.ToErrors();

        // Assert
        decoded[0].Type.Should().Be(
            ErrorType.Unexpected,
            "a newer peer adding an error type must not break an older client");
    }

    // ── RpcException.ToResult ──
    [Fact]
    public void ToResult_WithStructuredTrailers_ReturnsTheDecodedErrors()
    {
        // Arrange
        IReadOnlyList<Error> original = [Error.NotFoundError("Session.NotFound", "Session not found", source: "Svc")];
        var exception = original.ToRpcException();

        // Act
        var result = exception.ToResult(CancellationToken.None);

        // Assert
        result.IsFailure.Should().BeTrue();
        result.Errors.Should().BeEquivalentTo(original);
    }

    [Fact]
    public void ToResultOfT_WithStructuredTrailers_ReturnsTheDecodedErrors()
    {
        // Arrange
        IReadOnlyList<Error> original = [Error.Forbidden("Session.Forbidden", "Access denied.")];
        var exception = original.ToRpcException();

        // Act
        var result = exception.ToResult<int>(CancellationToken.None);

        // Assert
        result.IsFailure.Should().BeTrue();
        result.Errors.Should().BeEquivalentTo(original);
        result.Value.Should().Be(0);
    }

    [Fact]
    public void ToResult_WithoutTrailers_SynthesizesATransportError()
    {
        // Arrange
        var exception = new RpcException(new Status(StatusCode.Unavailable, "Connection reset"));

        // Act
        var result = exception.ToResult(CancellationToken.None, "GetEventLiveInfoAsync");

        // Assert
        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle();
        result.Errors[0].Code.Should().Be("Grpc.Unavailable");
        result.Errors[0].Message.Should().Be(ResultGrpcExtensions.TransportUnavailableMessage);
        result.Errors[0].Message.Should().NotContain("Connection reset", "the edge writes the message into the Problem Details a browser shows");
        result.Errors[0].Source.Should().Be("GetEventLiveInfoAsync");
        result.Errors[0].Type.Should().Be(ErrorType.Unavailable);
    }

    // Run 18 D8: a peer outage reached clients as a definitive 400 (Failure), so a booth scan showed
    // "not available" instead of the retry state. G13-2: a transport fault is a dependency that failed
    // or did not answer in time, so it is Unavailable (HTTP 503), not an Unexpected fault in this service
    // (HTTP 500). Internal is in the list because the client itself reports an open circuit breaker as
    // Internal; Cancelled is a cancellation the caller did not ask for.
    [Theory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Internal)]
    [InlineData(StatusCode.Unknown)]
    [InlineData(StatusCode.ResourceExhausted)]
    [InlineData(StatusCode.Cancelled)]
    [InlineData(StatusCode.Aborted)]
    [InlineData(StatusCode.DataLoss)]
    public void ToResult_TransportFaultWithoutTrailers_IsAnUnavailableDependency(StatusCode statusCode)
    {
        var exception = new RpcException(new Status(statusCode, "transport"));

        var result = exception.ToResult(CancellationToken.None, "Validate");
        var typed = exception.ToResult<int>(CancellationToken.None, "Validate");

        result.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.Unavailable);
        typed.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.Unavailable);
        result.Errors[0].Message.Should().Be(ResultGrpcExtensions.TransportUnavailableMessage, "the transport detail is diagnostic text a page would show the user");
        result.Errors[0].Message.Should().NotContain("transport");
        result.Errors[0].Code.Should().Be($"Grpc.{statusCode}");
        typed.Errors[0].Source.Should().Be("Validate");
    }

    // G13-2 split: a rejected credential (401/403 from the peer's edge) or a contract mismatch is a fault
    // in THIS service's configuration or deployment. Waiting does not cure it, so it stays Unexpected
    // (HTTP 500, which the failure alerts watch) instead of hiding as a retryable 503.
    [Theory]
    [InlineData(StatusCode.Unauthenticated)]
    [InlineData(StatusCode.PermissionDenied)]
    [InlineData(StatusCode.Unimplemented)]
    public void ToResult_CredentialOrContractFaultWithoutTrailers_IsUnexpected(StatusCode statusCode)
    {
        var exception = new RpcException(new Status(statusCode, "transport"));

        var result = exception.ToResult(CancellationToken.None, "Validate");
        var typed = exception.ToResult<int>(CancellationToken.None, "Validate");

        result.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.Unexpected);
        typed.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.Unexpected);
        result.Errors[0].Message.Should().Be(ResultGrpcExtensions.TransportRejectedMessage);
        result.Errors[0].Code.Should().Be($"Grpc.{statusCode}");
        typed.Errors[0].Source.Should().Be("Validate");
    }

    // ── G13-3: the caller's own cancellation propagates instead of becoming a failure ──
    [Fact]
    public void ToResult_WhenTheCallersTokenCancelledTheCall_RethrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var exception = new RpcException(new Status(StatusCode.Cancelled, "Call canceled by the client."));

        FluentActions.Invoking(() => exception.ToResult(cts.Token, "Validate"))
            .Should().Throw<OperationCanceledException>()
            .Which.Should().Match<OperationCanceledException>(e => e.CancellationToken == cts.Token && e.InnerException == exception);
        FluentActions.Invoking(() => exception.ToResult<int>(cts.Token, "Validate"))
            .Should().Throw<OperationCanceledException>()
            .Which.CancellationToken.Should().Be(cts.Token);
    }

    [Fact]
    public void ToResult_CancelledStatusWithAnUncancelledToken_IsAFailure()
    {
        using var cts = new CancellationTokenSource();
        var exception = new RpcException(new Status(StatusCode.Cancelled, "Cancelled by the peer."));

        var result = exception.ToResult<int>(cts.Token, "Validate");

        result.Errors.Should().ContainSingle().Which.Type.Should().Be(
            ErrorType.Unavailable,
            "a cancellation this caller did not ask for is the peer or the transport giving up");
    }

    [Fact]
    public void ToResult_AnotherStatusAfterTheTokenWasCancelled_IsStillDecoded()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        IReadOnlyList<Error> original = [Error.NotFoundError("Session.NotFound", "Session not found")];
        var exception = original.ToRpcException();

        var result = exception.ToResult(cts.Token, "Validate");

        result.Errors.Should().BeEquivalentTo(original, "only a Cancelled status is the caller's own cancellation");
    }

    [Fact]
    public void ToResultOfT_WithoutTrailers_SynthesizesATransportError()
    {
        // Arrange
        var exception = new RpcException(new Status(StatusCode.DeadlineExceeded, "Deadline Exceeded"));

        // Act
        var result = exception.ToResult<string>(CancellationToken.None, "GetSessionIdsByEventAsync");

        // Assert
        result.IsFailure.Should().BeTrue();
        result.Errors[0].Code.Should().Be("Grpc.DeadlineExceeded");
        result.Errors[0].Source.Should().Be("GetSessionIdsByEventAsync");
    }

    [Fact]
    public void ToResult_WhenSourceOmitted_StampsTheCallingMember()
    {
        // Arrange
        var exception = new RpcException(new Status(StatusCode.Internal, "Boom"));

        // Act
        var result = exception.ToResult(CancellationToken.None);

        // Assert
        result.Errors[0].Source.Should().Be(
            nameof(ToResult_WhenSourceOmitted_StampsTheCallingMember),
            "the source defaults to the caller, which is what the hand-written adapters passed by hand");
    }

    [Fact]
    public void ToResult_WithNullException_ThrowsArgumentNullException()
    {
        // Arrange
        RpcException exception = null!;

        // Act + Assert
        FluentActions.Invoking(() => exception.ToResult(CancellationToken.None, "Any"))
            .Should().Throw<ArgumentNullException>();
    }
}
