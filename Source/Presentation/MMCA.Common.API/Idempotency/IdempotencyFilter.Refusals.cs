using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.Localization;
using MMCA.Common.API.Middleware;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;

namespace MMCA.Common.API.Idempotency;

/// <content>The answers for a request the filter neither runs nor replays.</content>
public sealed partial class IdempotencyFilter
{
    /// <summary>
    /// The response for a duplicate whose original is still executing on another replica. Deliberately
    /// not a replay: there is nothing stored yet, and executing would duplicate the write. Marked with
    /// <see cref="IdempotentRequestInFlight"/>, so a client can tell this retryable 409 from a conflict.
    /// </summary>
    private static ObjectResult InFlightDuplicateResult(HttpContext httpContext)
    {
        httpContext.Response.Headers[IdempotentRequestInFlight.HeaderName] = IdempotentRequestInFlight.HeaderValue;

        var problemDetails = new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = "Request in progress",
            Detail = "A request with this Idempotency-Key is still being processed. Retry with the same key to receive its response.",
        };
        problemDetails.Extensions["errors"] = ErrorHttpMapping.BuildErrorsExtension(
            [Error.Conflict(IdempotentRequestInFlight.RequestInFlightCode, IdempotentRequestInFlight.Message, nameof(IdempotencyFilter))],
            httpContext.RequestServices?.GetService<IErrorLocalizer>());

        return new ObjectResult(problemDetails) { StatusCode = StatusCodes.Status409Conflict };
    }

    /// <summary>
    /// The response for a key that already answered a DIFFERENT payload. Replaying the stored
    /// response here would tell the client its new write succeeded when nothing ran, so the reuse
    /// is reported instead.
    /// </summary>
    /// <remarks>
    /// 422 rather than 409: this filter already spends 409 on "the original is still in flight",
    /// which is a retry-with-the-same-key situation. Key reuse with a different body is not
    /// retryable at all until the client picks a new key, so the two need distinct status codes.
    /// </remarks>
    private static ObjectResult BodyMismatchResult() =>
        new(new ProblemDetails
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Title = "Idempotency-Key reuse",
            Detail = "The Idempotency-Key was already used with a different request body.",
        })
        {
            StatusCode = StatusCodes.Status422UnprocessableEntity,
        };

    /// <summary>
    /// The response for a key that already answered a request to a DIFFERENT concrete target (path or
    /// query). The cache key holds the route template, so <c>PUT /orders/1</c> and <c>PUT /orders/2</c>
    /// share a key; replaying the first one's response to the second would report a write to a
    /// resource that was never touched. Same 422 as a body mismatch: the client reused a key it must
    /// not reuse.
    /// </summary>
    private static ObjectResult TargetMismatchResult() =>
        new(new ProblemDetails
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Title = "Idempotency-Key reuse",
            Detail = "The Idempotency-Key was already used for a different request target.",
        })
        {
            StatusCode = StatusCodes.Status422UnprocessableEntity,
        };
}
