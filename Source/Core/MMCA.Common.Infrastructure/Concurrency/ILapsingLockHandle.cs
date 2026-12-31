namespace MMCA.Common.Infrastructure.Concurrency;

/// <summary>
/// A lock handle whose store expires the lock on its own, for a holder that keeps the lock for its
/// whole time-to-live on purpose. Releasing such a handle finds the key gone, which is the plan
/// rather than an overrun, so it is not worth the warning an ordinary release logs.
/// </summary>
internal interface ILapsingLockHandle : IAsyncDisposable
{
    /// <summary>Releases the lock if it is still held, and says nothing when it had already expired.</summary>
    /// <returns>A task that completes when the attempt is over.</returns>
    ValueTask ReleaseAfterExpectedExpiryAsync();
}
