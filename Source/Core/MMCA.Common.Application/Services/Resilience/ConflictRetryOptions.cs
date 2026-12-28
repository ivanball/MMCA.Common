namespace MMCA.Common.Application.Services.Resilience;

/// <summary>How <see cref="IConflictRetry"/> runs one piece of work.</summary>
public sealed record ConflictRetryOptions
{
    /// <summary>How often work is tried when nothing else is said, the first time included.</summary>
    public const int DefaultMaxAttempts = 3;

    /// <summary>
    /// Gets how often the work is tried, the first time included. At least one. There is no wait between
    /// attempts: the one that won has already saved.
    /// </summary>
    public int MaxAttempts { get; init; } = DefaultMaxAttempts;

    /// <summary>
    /// Gets whether a save refused by a unique index is run again as well. Off by default, because a
    /// duplicate is usually the answer ("this address is taken") and not a race. Turn it on where the attempt
    /// looks first whether the row is there, or takes the next free number.
    /// </summary>
    public bool RetryUniqueViolations { get; init; }

    /// <summary>
    /// Gets the scope the caller already runs in, which the first attempt then uses, so work that meets no
    /// conflict costs no second scope. Without it every attempt has a fresh one, which is what a singleton
    /// needs.
    /// </summary>
    public IServiceProvider? CallerScope { get; init; }

    /// <summary>
    /// Gets what is called after a lost attempt that will be followed by another, with the number of the
    /// attempt that lost (the first is 1) and its conflict: to count it, or to log it in the caller's words.
    /// </summary>
    public Action<int, Exception>? OnRetry { get; init; }
}
