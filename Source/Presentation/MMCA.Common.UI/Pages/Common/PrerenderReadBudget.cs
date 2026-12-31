using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Services.Api;

namespace MMCA.Common.UI.Pages.Common;

/// <summary>
/// The time a page's reads may take while the server pre-renders it. The reads themselves are bounded
/// only by the API client's own timeout (90 seconds, on a web host that takes the resilience handler off
/// the client) and the shared read retry, so with the API unreachable a first visit could otherwise wait
/// a minute or more before the server answers the page at all. The pre-render gives up after
/// <see cref="Budget"/>; the interactive render runs the read again, unbounded, as before.
/// </summary>
public static class PrerenderReadBudget
{
    /// <summary>How long the pre-render waits for one read.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The failure a timed-out pre-render read records: the client timeout's own code and text, so a
    /// page words it like any other timeout.
    /// </summary>
    /// <typeparam name="T">The read's value type.</typeparam>
    /// <returns>The timeout failure.</returns>
    public static Result<T> TimedOut<T>() =>
        Result.Failure<T>(Error.Unexpected(
            HttpResultExecutor.TimeoutErrorCode,
            "The request timed out before the server responded.",
            nameof(PrerenderReadBudget)));

    /// <summary>
    /// Runs <paramref name="read"/>, bounded by <see cref="Budget"/> when <paramref name="bounded"/>
    /// (the pre-render), and answers <see cref="TimedOut{T}"/> when the budget runs out.
    /// </summary>
    /// <typeparam name="T">The read's value type.</typeparam>
    /// <param name="bounded">Whether to bound the read: <c>!RendererInfo.IsInteractive</c>.</param>
    /// <param name="timeProvider">The clock the budget runs on.</param>
    /// <param name="read">The read, given the token to honor.</param>
    /// <param name="cancellationToken">The page's own token; its cancellation is not a timeout and is rethrown.</param>
    /// <returns>The read's result, or the timeout failure.</returns>
    public static async Task<Result<T>> RunAsync<T>(
        bool bounded,
        TimeProvider timeProvider,
        Func<CancellationToken, Task<Result<T>>> read,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);

        if (!bounded)
        {
            return await read(cancellationToken);
        }

        using var budget = new CancellationTokenSource(Budget, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, cancellationToken);
        try
        {
            // WaitAsync too: a read that shares an in-flight fetch may not observe the token itself.
            return await read(linked.Token).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return TimedOut<T>();
        }
    }
}
