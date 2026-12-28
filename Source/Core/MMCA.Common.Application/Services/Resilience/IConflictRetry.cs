namespace MMCA.Common.Application.Services.Resilience;

/// <summary>
/// Runs a piece of work again, from the start and with nothing left over from the attempt that lost, when
/// its save collided with somebody else's. A handler takes this where the right answer to a conflict is
/// "read it again and decide again": a counter many visitors move, a number taken from a sequence, an event
/// that arrives twice at once.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a fresh scope.</b> After a refused save the unit of work still holds the old values, so saving once
/// more refuses once more or, worse, writes a decision made on what is no longer true. Every attempt that
/// follows a lost one therefore resolves its services from a new scope, which carries the caller's tenant,
/// correlation id and signed-in user.
/// </para>
/// <para>
/// <b>Everything inside runs again.</b> Keep an email, a payment call or anything else that cannot be undone
/// outside the attempt, and take every service the attempt uses from the provider it is given, never from the
/// constructor of the class around it.
/// </para>
/// <para>
/// Safe to take in a singleton, which integration event handlers are.
/// </para>
/// </remarks>
public interface IConflictRetry
{
    /// <summary>
    /// Runs <paramref name="attempt"/> until it returns, or until the attempts are used up. What it returns is
    /// the answer, a failed <c>Result</c> included: only a save conflict is run again, and every other
    /// exception comes out at once. The last conflict comes out as it is, which the API answers with 409.
    /// </summary>
    /// <typeparam name="TResult">What the work returns.</typeparam>
    /// <param name="attempt">
    /// The whole unit of work: read, decide, save. It takes its services from the provider it is given.
    /// </param>
    /// <param name="options">How often to try and what counts as a conflict; the defaults when omitted.</param>
    /// <param name="cancellationToken">Passed to the attempt, and checked before each further one.</param>
    /// <returns>What the attempt that went through returned.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Fewer than one attempt was asked for.</exception>
    /// <exception cref="InvalidOperationException">
    /// The caller has a transaction open: a fresh scope would not be part of it.
    /// </exception>
    Task<TResult> RunAsync<TResult>(
        Func<IServiceProvider, CancellationToken, Task<TResult>> attempt,
        ConflictRetryOptions? options = null,
        CancellationToken cancellationToken = default);
}
