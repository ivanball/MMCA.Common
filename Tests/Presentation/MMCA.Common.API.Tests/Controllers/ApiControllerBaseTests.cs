using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Controllers;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.API.Tests.Controllers;

public sealed class ApiControllerBaseTests
{
    private static TestApiController CreateController() =>
        new()
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

    // Single-error smoke: the ErrorType-to-status matrix is owned by ErrorHttpMappingTests.
    [Fact]
    public void HandleFailure_WithUnexpectedError_Returns500()
    {
        TestApiController sut = CreateController();
        Error[] errors = [Error.Unexpected("Test.Unexpected", "The server broke")];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var problemDetails = result.Value as ProblemDetails;
        problemDetails.Should().NotBeNull();
        problemDetails!.Title.Should().Be("Operation failed");
    }

    [Fact]
    public void HandleFailure_WithNullErrors_Returns500()
    {
        TestApiController sut = CreateController();

        ObjectResult result = sut.InvokeHandleFailure(null!);

        result.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var problemDetails = result.Value as ProblemDetails;
        problemDetails.Should().NotBeNull();
        problemDetails!.Title.Should().Be("Unknown error");
    }

    [Fact]
    public void HandleFailure_WithEmptyErrors_Returns500()
    {
        TestApiController sut = CreateController();

        ObjectResult result = sut.InvokeHandleFailure([]);

        result.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var problemDetails = result.Value as ProblemDetails;
        problemDetails.Should().NotBeNull();
        problemDetails!.Title.Should().Be("Unknown error");
    }

    [Fact]
    public void HandleFailure_WithMultipleErrors_UsesMostSevereErrorTypeForStatusCode()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.NotFoundError("Test.NotFound", "Entity not found"),
            Error.Validation("Test.Validation", "Validation failed"),
            Error.Conflict("Test.Conflict", "Conflict detected")
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        // Conflict outranks NotFound, so position no longer decides the status.
        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public void HandleFailure_ForbiddenBehindValidation_IsNotDowngradedTo400()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.Validation("Test.Validation", "Validation failed"),
            Error.Forbidden("Test.Forbidden", "Access denied")
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public void HandleFailure_UnexpectedBehindOtherErrors_Returns500()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.Validation("Test.Validation", "Validation failed"),
            Error.Forbidden("Test.Forbidden", "Access denied"),
            Error.Unexpected("Test.Unexpected", "The server broke")
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public void HandleFailure_UnauthorizedOutranksForbidden()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.Forbidden("Test.Forbidden", "Access denied"),
            Error.Unauthorized("Test.Unauthorized", "Not authenticated")
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public void HandleFailure_WithEqualRankErrors_KeepsTheEarliestError()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.Validation("Test.Validation", "Validation failed"),
            Error.Invariant("Test.Invariant", "Invariant violated"),
            Error.Validation("Test.Validation.Second", "Another validation failure")
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public void HandleFailure_RankedStatus_StillListsEveryError()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.Validation("Test.Validation", "Validation failed"),
            Error.Unexpected("Test.Unexpected", "The server broke")
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);

        var problemDetails = result.Value as ProblemDetails;
        problemDetails.Should().NotBeNull();
        var errorEntries = problemDetails!.Extensions["errors"] as object[];
        errorEntries.Should().NotBeNull();
        errorEntries!.Should().HaveCount(2, "ranking only picks the status; the RFC 9457 payload keeps every error");
    }

    [Fact]
    public void HandleFailure_AggregatedCombineResult_UsesMostSevereStatus()
    {
        TestApiController sut = CreateController();
        var combined = Result.Combine(
            Result.Failure(Error.Validation("Test.Validation", "Validation failed")),
            Result.Failure(Error.Forbidden("Test.Forbidden", "Access denied")));

        ObjectResult result = sut.InvokeHandleFailure(combined.Errors);

        result.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public void HandleFailure_IncludesErrorDetailsInExtensions()
    {
        TestApiController sut = CreateController();
        Error[] errors = [Error.Validation("Field.Required", "Name is required", "CreateOrder", "Name")];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        var problemDetails = result.Value as ProblemDetails;
        problemDetails.Should().NotBeNull();
        problemDetails!.Title.Should().Be("Operation failed");
        problemDetails.Detail.Should().Be("One or more errors occurred.");
        problemDetails.Extensions.Should().ContainKey("errors");

        var errorEntries = problemDetails.Extensions["errors"] as object[];
        errorEntries.Should().NotBeNull();
        errorEntries!.Should().HaveCount(1);

        // Anonymous types are internal to the declaring assembly, so use reflection
        object entry = errorEntries[0];
        System.Type entryType = entry.GetType();

        entryType.GetProperty("Code")!.GetValue(entry).Should().Be("Field.Required");
        entryType.GetProperty("Message")!.GetValue(entry).Should().Be("Name is required");
        entryType.GetProperty("Type")!.GetValue(entry).Should().Be("Validation");
        entryType.GetProperty("Source")!.GetValue(entry).Should().Be("CreateOrder");
        entryType.GetProperty("Target")!.GetValue(entry).Should().Be("Name");
    }

    // ── Retry-After on a 429 (Store manual test Run 4, O6b) ──
    [Fact]
    public void HandleFailure_TooManyRequestsWithRetryAfter_SetsTheHeaderInWholeSecondsRoundedUp()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.TooManyRequests("Auth.TooManyAttempts", "Locked") with { RetryAfter = TimeSpan.FromSeconds(21.2) },
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        sut.Response.Headers.RetryAfter.ToString().Should().Be("22");
    }

    [Fact]
    public void HandleFailure_TooManyRequestsWithoutRetryAfter_SendsNoHeader()
    {
        TestApiController sut = CreateController();
        Error[] errors = [Error.TooManyRequests("Auth.TooManyAttempts", "Locked")];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        sut.Response.Headers.ContainsKey("Retry-After").Should().BeFalse();
    }

    [Fact]
    public void HandleFailure_SeveralHints_SendsTheLongest()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.TooManyRequests("A", "Locked") with { RetryAfter = TimeSpan.FromSeconds(5) },
            Error.TooManyRequests("B", "Locked") with { RetryAfter = TimeSpan.FromSeconds(40) },
            Error.TooManyRequests("C", "Locked"),
        ];

        sut.InvokeHandleFailure(errors);

        sut.Response.Headers.RetryAfter.ToString().Should().Be("40");
    }

    [Fact]
    public void HandleFailure_MoreSevereStatusThan429_SendsNoRetryAfter()
    {
        // A 500 travelling with a throttled error answers 500, and a Retry-After on it would mislead.
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.TooManyRequests("Auth.TooManyAttempts", "Locked") with { RetryAfter = TimeSpan.FromSeconds(30) },
            Error.Unexpected("Boom", "Failed"),
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        sut.Response.Headers.ContainsKey("Retry-After").Should().BeFalse();
    }

    // ── 503 for a dependency outage, with Retry-After when the producer knows it ──
    [Fact]
    public void HandleFailure_Unavailable_Returns503()
    {
        TestApiController sut = CreateController();
        Error[] errors = [Error.Unavailable("Storage.Unavailable", "The store did not answer")];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        sut.Response.Headers.ContainsKey("Retry-After").Should().BeFalse();
    }

    [Fact]
    public void HandleFailure_UnavailableWithRetryAfter_SetsTheHeader()
    {
        TestApiController sut = CreateController();
        Error[] errors =
        [
            Error.Validation("Field.Required", "Name is required"),
            Error.Unavailable("Storage.Unavailable", "The store did not answer") with { RetryAfter = TimeSpan.FromSeconds(30) },
        ];

        ObjectResult result = sut.InvokeHandleFailure(errors);

        result.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        sut.Response.Headers.RetryAfter.ToString().Should().Be("30");
    }
}

internal sealed class TestApiController : ApiControllerBase
{
    public ObjectResult InvokeHandleFailure(IEnumerable<Error> errors) =>
        HandleFailure(errors);
}
