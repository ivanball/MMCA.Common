using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.API.Middleware;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using Moq;

namespace MMCA.Common.API.Tests.Middleware;

/// <summary>
/// PER-201: a commit with an unknown outcome is answered with a CODED 500, so a client can tell it
/// from an ordinary server fault and never resends the write automatically. The wire contract is
/// asserted end to end: what the handler writes is what <see cref="ProblemDetailsResultReader"/>
/// parses back on the client.
/// </summary>
public sealed class CommitOutcomeUnknownHandlingTests
{
    [Fact]
    public async Task GlobalExceptionHandler_WithAnAmbiguousCommit_Returns500_MarkedWithTheHeader()
    {
        var (handled, httpContext, _) = await HandleAsync(new TransactionCommitAmbiguousException());

        handled.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError,
            "the outcome is unknown, which is a server-side condition, not a caller fault");
        httpContext.Response.Headers[CommitOutcomeUnknown.HeaderName].ToString()
            .Should().Be(CommitOutcomeUnknown.HeaderValue);
    }

    [Fact]
    public async Task GlobalExceptionHandler_WithAnAmbiguousCommit_WritesTheCodeTheClientReadsBack()
    {
        var (_, _, context) = await HandleAsync(new TransactionCommitAmbiguousException(new TimeoutException("Commit timed out.")));

        context.Should().NotBeNull();
        context!.ProblemDetails.Status.Should().Be(StatusCodes.Status500InternalServerError);
        context.ProblemDetails.Detail.Should().Be(CommitOutcomeUnknown.Message);
        context.ProblemDetails.Detail.Should().NotContain("try again", "a blind resend may duplicate the write");

        var json = JsonSerializer.Serialize(context.ProblemDetails);
        var errors = ProblemDetailsResultReader.ParseProblemDetails(StatusCodes.Status500InternalServerError, json);

        var error = errors.Should().ContainSingle().Subject;
        CommitOutcomeUnknown.Is(error).Should().BeTrue();
        error.Type.Should().Be(ErrorType.Unexpected);
    }

    [Fact]
    public async Task GlobalExceptionHandler_WithAnyOtherException_DoesNotMarkTheResponse()
    {
        var (_, httpContext, context) = await HandleAsync(new InvalidOperationException("Something else."));

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        httpContext.Response.Headers.ContainsKey(CommitOutcomeUnknown.HeaderName).Should().BeFalse();
        context!.ProblemDetails.Extensions.Should().NotContainKey("errors");
    }

    private static async Task<(bool Handled, DefaultHttpContext HttpContext, ProblemDetailsContext? Context)> HandleAsync(Exception exception)
    {
        ProblemDetailsContext? captured = null;
        var problemDetailsService = new Mock<IProblemDetailsService>();
        problemDetailsService.Setup(x => x.TryWriteAsync(It.IsAny<ProblemDetailsContext>()))
            .Callback<ProblemDetailsContext>(ctx => captured = ctx)
            .ReturnsAsync(true);
        var sut = new GlobalExceptionHandler(problemDetailsService.Object, NullLogger<GlobalExceptionHandler>.Instance);
        var httpContext = new DefaultHttpContext();

        var handled = await sut.TryHandleAsync(httpContext, exception, TestContext.Current.CancellationToken);

        return (handled, httpContext, captured);
    }
}
