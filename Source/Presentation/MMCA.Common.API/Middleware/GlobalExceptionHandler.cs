using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Localization;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;

namespace MMCA.Common.API.Middleware;

/// <summary>
/// Catch-all exception handler that converts any unhandled exception into an HTTP 500
/// ProblemDetails response. Must be registered last in the exception handler pipeline so
/// that more specific handlers (cancellation, database update, validation) get first chance.
/// <para>
/// It maps two exception types before falling back to 500. A
/// <see cref="CrossTenantWriteException"/> is a caller fault, not a server fault, and is answered
/// with <c>400 Bad Request</c>. The mapping lives here rather than in its own handler because the
/// exception derives from <see cref="InvalidOperationException"/>, so nothing ahead of this handler
/// claims it, and every other save-time invariant failure of that family still ends at the 500.
/// </para>
/// <para>
/// A <see cref="BadHttpRequestException"/> (a body over the endpoint's request size limit, or an
/// unreadable request) is also a caller fault: it is answered with the status the exception carries,
/// passed through unchanged (413 for an oversize body, typically 400 otherwise, and any other client
/// status the server set), titled "Payload Too Large" for a 413 and "Bad Request" for everything
/// else, and logged at Warning.
/// </para>
/// <para>
/// A <see cref="TransactionCommitAmbiguousException"/> (a commit that failed with an unknown
/// outcome) stays a 500, logged at Error, but a CODED one: the Problem Details <c>errors</c> array
/// carries <see cref="CommitOutcomeUnknown.Code"/> and the response carries
/// <see cref="CommitOutcomeUnknown.HeaderName"/>, so a client can tell it from an ordinary server
/// fault and must not resend the write automatically (see <see cref="CommitOutcomeUnknown"/>).
/// </para>
/// </summary>
/// <param name="problemDetailsService">The service used to write RFC 9457 problem details.</param>
/// <param name="logger">Logger for recording unhandled exceptions.</param>
public sealed class GlobalExceptionHandler(
    IProblemDetailsService problemDetailsService,
    ILogger<GlobalExceptionHandler> logger)
    : IExceptionHandler
{
    /// <summary>The problem title reported for a write rejected at the tenant boundary.</summary>
    internal const string CrossTenantWriteTitle = "Tenant write rejected";

    /// <summary>
    /// The problem detail reported for a write rejected at the tenant boundary. Deliberately free of
    /// anything the exception carries: the entity type and both tenant ids are server-side state,
    /// and echoing a tenant id back tells an unauthorized caller which tenant owns the row it just
    /// tried to write. The log entry keeps the full failure for the operator.
    /// </summary>
    internal const string CrossTenantWriteDetail =
        "The request did not carry a tenant that may perform this write. Supply the tenant on the "
        + "request (the configured tenant claim or header) and retry as a tenant you belong to.";

    /// <inheritdoc />
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is CrossTenantWriteException crossTenantWrite)
        {
            // Warning, not error: the request was refused exactly as designed, and a tenant-scoped
            // API answering 400 to an untenanted write is routine rather than a server fault.
            logger.LogWarning(crossTenantWrite, "Save rejected at the tenant boundary");

            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                Exception = exception,
                ProblemDetails = new ProblemDetails
                {
                    Status = httpContext.Response.StatusCode,
                    Title = CrossTenantWriteTitle,
                    Detail = CrossTenantWriteDetail
                }
            }).ConfigureAwait(false);
        }

        if (exception is BadHttpRequestException badRequest)
        {
            // Warning, not error: the server (Kestrel or model binding) rejected a malformed or
            // oversize request, which is a caller fault. The exception already carries the status
            // to answer, and it is passed through unchanged: 413 for a body over the endpoint's size
            // limit, typically 400 otherwise, and whatever other client status the server set.
            logger.LogWarning(badRequest, "Bad request rejected with status {StatusCode}", badRequest.StatusCode);

            httpContext.Response.StatusCode = badRequest.StatusCode;
            return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                Exception = exception,
                ProblemDetails = new ProblemDetails
                {
                    Status = badRequest.StatusCode,
                    Title = badRequest.StatusCode == StatusCodes.Status413PayloadTooLarge
                        ? "Payload Too Large"
                        : "Bad Request",
                    Detail = badRequest.StatusCode == StatusCodes.Status413PayloadTooLarge
                        ? "The request body exceeds the size this endpoint accepts."
                        : "The request could not be read."
                }
            }).ConfigureAwait(false);
        }

        if (exception is TransactionCommitAmbiguousException commitUnknown)
        {
            return await WriteCommitOutcomeUnknownAsync(httpContext, commitUnknown).ConfigureAwait(false);
        }

        logger.LogError(exception, "Unhandled exception occurred");

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Status = httpContext.Response.StatusCode,
                Title = "Internal Server Error",
                Detail = "An error occurred while processing your request. Please try again"
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers a commit with an unknown outcome: a 500 that carries
    /// <see cref="CommitOutcomeUnknown.Code"/> in its <c>errors</c> array and the
    /// <see cref="CommitOutcomeUnknown.HeaderName"/> header. The detail never says "try again": a
    /// blind resend re-executes the handler, because the idempotency record is stored only for a 2xx.
    /// </summary>
    private async ValueTask<bool> WriteCommitOutcomeUnknownAsync(HttpContext httpContext, TransactionCommitAmbiguousException exception)
    {
        logger.LogError(exception, "Transaction commit failed with an unknown outcome");

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        httpContext.Response.Headers[CommitOutcomeUnknown.HeaderName] = CommitOutcomeUnknown.HeaderValue;

        var problemDetails = new ProblemDetails
        {
            Status = StatusCodes.Status500InternalServerError,
            Title = "Commit outcome unknown",
            Detail = CommitOutcomeUnknown.Message
        };
        problemDetails.Extensions["errors"] = ErrorHttpMapping.BuildErrorsExtension(
            [Error.Unexpected(CommitOutcomeUnknown.Code, CommitOutcomeUnknown.Message)],
            httpContext.RequestServices?.GetService<IErrorLocalizer>());

        return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = problemDetails
        }).ConfigureAwait(false);
    }
}
