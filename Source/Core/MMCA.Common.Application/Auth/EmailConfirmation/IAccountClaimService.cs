using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Auth.EmailConfirmation;

/// <summary>
/// The account-proof steps an email confirmation needs for an unconfirmed account that already holds a
/// password: verify the current password under the sign-in lockout accounting, or let the mailbox owner
/// claim the account with a new password (every refresh session revoked, any second factor removed).
/// </summary>
/// <remarks>
/// Registered by <c>AddEmailConfirmation</c>, so an app that wires <c>ConfirmEmailHandlerBase</c> gets it
/// without a registration of its own. It changes the account aggregate but never saves it: the caller
/// owns the unit of work. The refresh-session revocation and the second-factor removal persist through
/// their own stores, before the account changes, matching <c>ResetPasswordHandlerBase</c>.
/// </remarks>
public interface IAccountClaimService
{
    /// <summary>
    /// Verifies <paramref name="currentPassword"/> against the account's stored credential exactly as a
    /// password sign-in does: a locked address is refused before the check, a wrong password counts as a
    /// failed attempt, and a right one changes nothing (the caller clears the counter once its write
    /// succeeds, through <see cref="ClearFailedAttemptsAsync"/>).
    /// </summary>
    /// <param name="user">The account's credential material.</param>
    /// <param name="email">The address that keys the lockout counter.</param>
    /// <param name="currentPassword">The password the caller supplied.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success, the lockout refusal, or <c>Auth.InvalidCredentials</c>.</returns>
    Task<Result> VerifyCurrentPasswordAsync(
        IAuthUser user,
        string email,
        string currentPassword,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The mailbox owner claims the account: revokes every refresh session the account holds, removes
    /// any enrolled (or pending) second factor, then applies <paramref name="newPassword"/> to the
    /// tracked account for the caller's save.
    /// </summary>
    /// <param name="userId">The account's id.</param>
    /// <param name="user">The tracked account.</param>
    /// <param name="newPassword">The new password (already validated against the password policy).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success, or the first failure (nothing further applied).</returns>
    Task<Result> ClaimWithNewPasswordAsync(
        UserIdentifierType userId,
        IPasswordChangeableUser user,
        string newPassword,
        CancellationToken cancellationToken = default);

    /// <summary>Clears the sign-in lockout counter for <paramref name="email"/>, as a successful sign-in does.</summary>
    /// <param name="email">The address that keys the lockout counter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the counter is cleared.</returns>
    Task ClearFailedAttemptsAsync(string email, CancellationToken cancellationToken = default);
}
