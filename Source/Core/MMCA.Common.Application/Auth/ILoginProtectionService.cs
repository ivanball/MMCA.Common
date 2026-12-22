using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Auth;

/// <summary>
/// Provides brute-force and rate-limiting protection for authentication workflows.
/// Implementations use a distributed or in-memory store to track failed login attempts
/// per account and client network, and per account, and registration attempts per IP address.
/// </summary>
/// <remarks>
/// <para>
/// <b>Pass the client address</b> (STRIDE-D-002). The overloads that take <c>clientIpAddress</c> count
/// failures per account AND client network, so a lockout tripped from one network refuses only that
/// network, and a separate, much higher per-account ceiling still stops a guesser spread across many
/// networks. The email-only overloads are obsolete: they forward a <see langword="null"/> address, which
/// counts in the account's shared "unknown network" bucket.
/// </para>
/// <para>
/// The new overloads have default implementations that call the email-only ones, so an implementation
/// written against an earlier version keeps compiling and keeps its email-only behavior.
/// </para>
/// </remarks>
public interface ILoginProtectionService
{
    /// <summary>
    /// Checks whether the specified email is currently locked out due to excessive failed login attempts.
    /// </summary>
    /// <param name="email">The email to check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see cref="Result.Success()"/> if not locked out; a failure result with an appropriate error otherwise.</returns>
#pragma warning disable S1133 // Deprecated on purpose (STRIDE-D-002): kept so existing callers and implementations compile.
    [Obsolete("Pass the client address so a lockout applies to the network the failures came from: use the overload that takes clientIpAddress (STRIDE-D-002).")]
#pragma warning restore S1133
    Task<Result> CheckLockoutAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether the account is locked out for the client's network, or locked out everywhere by
    /// the per-account ceiling.
    /// </summary>
    /// <param name="email">The email to check.</param>
    /// <param name="clientIpAddress">
    /// The client's address, or <see langword="null"/> when it is unknown (counted in one shared
    /// "unknown network" bucket per account).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see cref="Result.Success()"/> if not locked out; a failure result with an appropriate error otherwise.</returns>
    Task<Result> CheckLockoutAsync(string email, string? clientIpAddress, CancellationToken cancellationToken = default)
#pragma warning disable CS0618 // The compatibility default: an older implementation keeps its email-only behavior.
        => CheckLockoutAsync(email, cancellationToken);
#pragma warning restore CS0618

    /// <summary>
    /// Records a failed login attempt for the specified email and applies exponential backoff lockout
    /// when the maximum number of failed attempts is exceeded.
    /// </summary>
    /// <param name="email">The email that failed authentication.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
#pragma warning disable S1133 // Deprecated on purpose (STRIDE-D-002): kept so existing callers and implementations compile.
    [Obsolete("Pass the client address so a lockout applies to the network the failures came from: use the overload that takes clientIpAddress (STRIDE-D-002).")]
#pragma warning restore S1133
    Task IncrementFailedAttemptsAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a failed attempt against the account on the client's network and against the account's
    /// per-account ceiling, and applies an exponential backoff lockout to whichever reaches its limit.
    /// </summary>
    /// <param name="email">The email that failed authentication.</param>
    /// <param name="clientIpAddress">The client's address, or <see langword="null"/> when it is unknown.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task IncrementFailedAttemptsAsync(string email, string? clientIpAddress, CancellationToken cancellationToken = default)
#pragma warning disable CS0618 // The compatibility default: an older implementation keeps its email-only behavior.
        => IncrementFailedAttemptsAsync(email, cancellationToken);
#pragma warning restore CS0618

    /// <summary>
    /// Resets the failed attempt counter and lockout for the specified email after a successful login.
    /// </summary>
    /// <param name="email">The email to reset.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
#pragma warning disable S1133 // Deprecated on purpose (STRIDE-D-002): kept so existing callers and implementations compile.
    [Obsolete("Pass the client address so a lockout applies to the network the failures came from: use the overload that takes clientIpAddress (STRIDE-D-002).")]
#pragma warning restore S1133
    Task ResetFailedAttemptsAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the account's failures and lockout on the client's network and its per-account count and
    /// lockout, after the caller proved the account (a sign-in, a password reset, a claim).
    /// </summary>
    /// <remarks>
    /// A lockout on another network is not lifted: the keys are per network, so it simply expires (at
    /// most <c>LoginProtectionSettings.MaxLockoutSeconds</c>).
    /// </remarks>
    /// <param name="email">The email to reset.</param>
    /// <param name="clientIpAddress">The client's address, or <see langword="null"/> when it is unknown.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task ResetFailedAttemptsAsync(string email, string? clientIpAddress, CancellationToken cancellationToken = default)
#pragma warning disable CS0618 // The compatibility default: an older implementation keeps its email-only behavior.
        => ResetFailedAttemptsAsync(email, cancellationToken);
#pragma warning restore CS0618

    /// <summary>
    /// Checks whether the specified IP address has exceeded the registration rate limit.
    /// Returns <see cref="Result.Success()"/> when no IP is provided or the limit is not reached.
    /// </summary>
    /// <param name="ipAddress">The client IP address, or <see langword="null"/> to skip the check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see cref="Result.Success()"/> if within limit; a failure result otherwise.</returns>
    Task<Result> CheckRegistrationRateLimitAsync(string? ipAddress, CancellationToken cancellationToken = default);

    /// <summary>
    /// Increments the registration count for the specified IP address.
    /// </summary>
    /// <param name="ipAddress">The client IP address, or <see langword="null"/> to skip.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task IncrementRegistrationCountAsync(string? ipAddress, CancellationToken cancellationToken = default);
}
