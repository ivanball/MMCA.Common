using Grpc.Core;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace MMCA.Common.Grpc.Middleware;

/// <summary>
/// Answers 503 ProblemDetails for a request that failed because a service it calls is unavailable: an
/// <see cref="RpcException"/> with status Unavailable or DeadlineExceeded, or a call the resilience
/// pipeline refused or cut off (an open breaker, the concurrency limit, a timeout). Every other status is left to the handlers after it.
/// </summary>
/// <remarks>
/// A request the caller aborted is left alone: its internal call ends with the same exceptions, and
/// there is nobody to answer. The RPC detail names internal hosts, so it goes to the log only.
/// </remarks>
/// <param name="problemDetailsService">Writes the RFC 9457 problem details.</param>
/// <param name="logger">Receives the failure.</param>
internal sealed partial class UnavailableDependencyExceptionHandler(
    IProblemDetailsService problemDetailsService,
    ILogger<UnavailableDependencyExceptionHandler> logger) : IExceptionHandler
{
    /// <inheritdoc />
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (httpContext.RequestAborted.IsCancellationRequested || !IsUnavailable(exception))
        {
            return false;
        }

        LogDependencyUnavailable(logger, exception);

        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;

        // Handled even when no body can be written (a client that accepts no JSON): the status is the
        // answer, and the catch-all would turn it into a 500.
        _ = await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Service Unavailable",
                Detail = "A service this request needs is not available right now. Please try again in a moment.",
            },
        }).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Whether the failure means "the other service did not answer". A call the resilience pipeline
    /// refused or cut off surfaces as an <see cref="RpcException"/> with status Internal that carries
    /// the pipeline's exception, so that one is looked at too.
    /// </summary>
    /// <param name="exception">The unhandled exception.</param>
    /// <returns><see langword="true"/> for an unavailable dependency.</returns>
    private static bool IsUnavailable(Exception? exception) => exception switch
    {
        BrokenCircuitException or RateLimiterRejectedException or TimeoutRejectedException => true,
        RpcException rpc => rpc.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded
            || rpc.Status.DebugException is BrokenCircuitException or RateLimiterRejectedException or TimeoutRejectedException,
        _ => false,
    };

    [LoggerMessage(Level = LogLevel.Error, Message = "A service this request depends on is unavailable; answering 503.")]
    private static partial void LogDependencyUnavailable(ILogger logger, Exception exception);
}
