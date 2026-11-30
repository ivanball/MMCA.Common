using System.Globalization;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// The execution budget shared by <see cref="TimeoutCommandDecorator{TCommand, TResult}"/> and
/// <see cref="TimeoutQueryDecorator{TQuery, TResult}"/>, so the two cannot drift.
/// </summary>
internal static class TimeoutBudget
{
    /// <summary>
    /// Runs <paramref name="next"/> under the request's <see cref="IHasTimeout"/> budget, turning an
    /// expired budget into a <c>Request.TimedOut</c> failure.
    /// </summary>
    /// <typeparam name="TRequest">The command or query type.</typeparam>
    /// <typeparam name="TResult">The handler's result type.</typeparam>
    /// <param name="request">The command or query.</param>
    /// <param name="kind">"command" or "query", used in the failure message.</param>
    /// <param name="next">The inner handler.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The inner result, or the timeout failure.</returns>
    /// <remarks>
    /// A budget of <see cref="TimeSpan.Zero"/> or less is "no budget" and passes the caller's token
    /// through untouched. Cancellation raised by the CALLER's token is rethrown unchanged; only the
    /// budget's own expiry becomes a failure result.
    /// </remarks>
    internal static async Task<TResult> RunAsync<TRequest, TResult>(
        TRequest request,
        string kind,
        Func<TRequest, CancellationToken, Task<TResult>> next,
        CancellationToken cancellationToken)
    {
        if (request is not IHasTimeout hasTimeout || hasTimeout.Timeout <= TimeSpan.Zero)
            return await next(request, cancellationToken).ConfigureAwait(false);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(hasTimeout.Timeout);

        try
        {
            return await next(request, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var requestName = typeof(TRequest).Name;
            CqrsMetrics.RecordTimeout(requestName);

            return ResultFailure<TResult>.From([Error.Unavailable(
                "Request.TimedOut",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The {kind} did not complete within its {hasTimeout.Timeout.TotalSeconds:0.###}s budget."),
                source: requestName)]);
        }
    }
}
