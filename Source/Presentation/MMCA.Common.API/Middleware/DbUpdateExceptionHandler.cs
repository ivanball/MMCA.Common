using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Concurrency;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

namespace MMCA.Common.API.Middleware;

/// <summary>
/// Translates EF Core <see cref="DbUpdateException"/> into an HTTP 409 Conflict
/// ProblemDetails response. This covers concurrency conflicts, unique-constraint
/// violations, and foreign-key failures. The detail is a fixed generic message, so no
/// database schema or constraint name leaks to the client; the full exception is logged.
/// <para>
/// The log level follows whether the conflict is an expected outcome of concurrent use. A concurrency
/// conflict (<see cref="DbUpdateConcurrencyException"/>) and a unique-key race (classified by the host's
/// <see cref="IUniqueConstraintViolationDetector"/>; <c>AddInfrastructure</c> registers the SQL Server
/// classifier for every engine unless the host registered its own first)
/// are logged at Warning: two users saving the same row, or inserting the same key, is normal traffic.
/// Everything else (a foreign-key failure, truncation, a check constraint, an unclassified provider
/// error) stays at Error, because no retry fixes it and somebody has to look.
/// </para>
/// </summary>
/// <param name="problemDetailsService">The service used to write RFC 9457 problem details.</param>
/// <param name="logger">Logger for recording database update exceptions.</param>
public sealed class DbUpdateExceptionHandler(
    IProblemDetailsService problemDetailsService,
    ILogger<DbUpdateExceptionHandler> logger)
    : IExceptionHandler
{
    /// <inheritdoc />
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is not DbUpdateException dbUpdateException)
            return false;

        if (IsExpectedConflict(httpContext, dbUpdateException))
        {
            logger.LogWarning(dbUpdateException, "Database update conflict (concurrency or unique key) answered 409");
        }
        else
        {
            logger.LogError(dbUpdateException, "Unhandled database update exception occurred");
        }

        // Only the concurrency kind is counted: a unique-key or foreign-key failure is a different
        // problem with its own remedy, and folding it in would hide the contention signal.
        if (dbUpdateException is DbUpdateConcurrencyException concurrencyException)
        {
            ConcurrencyConflictMetrics.RecordConflict(concurrencyException);
        }

        httpContext.Response.StatusCode = StatusCodes.Status409Conflict;

        // Return a generic message to the client to avoid leaking database schema information.
        // The full exception details are already captured by the Warning or Error log call above.
        var detail = "A data conflict occurred. Please retry or contact support.";

        var context = new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Status = httpContext.Response.StatusCode,
                Title = "Database Update Exception",
                Detail = detail
            }
        };

        return await problemDetailsService.TryWriteAsync(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the failure is a conflict concurrent use produces on its own: a concurrency token
    /// mismatch, or a unique-key violation the host's detector recognizes. With no detector registered
    /// only the concurrency kind qualifies.
    /// </summary>
    private static bool IsExpectedConflict(HttpContext httpContext, DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException
        || httpContext.RequestServices?.GetService<IUniqueConstraintViolationDetector>()?.IsUniqueConstraintViolation(exception) == true;
}
