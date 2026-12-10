using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Auth.EmailConfirmation;

/// <summary>
/// The framework's <see cref="IAccountClaimService"/>, over the same password hasher, lockout service
/// and session revocation that password sign-in and <c>ResetPasswordHandlerBase</c> use.
/// </summary>
/// <param name="passwordHasher">Verifies the current password and derives the new one.</param>
/// <param name="loginProtection">The sign-in lockout the current-password proof is counted against.</param>
/// <param name="refreshSessions">The refresh-session store a claim revokes every session in.</param>
/// <param name="twoFactorStore">
/// The app's two-factor store a claim removes a second factor through, or <see langword="null"/> on a
/// host that has not adopted two-factor authentication.
/// </param>
/// <param name="timeProvider">Optional clock used to stamp the revocation; defaults to the system clock.</param>
public sealed class AccountClaimService(
    IPasswordHasher passwordHasher,
    ILoginProtectionService loginProtection,
    IRefreshSessionStore refreshSessions,
    ITwoFactorStore? twoFactorStore = null,
    TimeProvider? timeProvider = null) : IAccountClaimService
{
    /// <inheritdoc />
    public async Task<Result> VerifyCurrentPasswordAsync(
        IAuthUser user,
        string email,
        string currentPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        // No client address reaches a claim (it runs as a command), so it counts in the account's
        // unknown-network bucket. Not an anonymous lockout lever: the caller already presented the
        // emailed confirmation token.
        var lockout = await loginProtection.CheckLockoutAsync(email, clientIpAddress: null, cancellationToken).ConfigureAwait(false);
        if (lockout.IsFailure)
        {
            return lockout;
        }

        if (passwordHasher.VerifyPassword(currentPassword, user.PasswordHash, user.PasswordSalt))
        {
            return Result.Success();
        }

        await loginProtection.IncrementFailedAttemptsAsync(email, clientIpAddress: null, cancellationToken).ConfigureAwait(false);
        return Result.Failure(
            Error.Unauthorized("Auth.InvalidCredentials", "The password is incorrect.", nameof(VerifyCurrentPasswordAsync)));
    }

    /// <inheritdoc />
    public async Task<Result> ClaimWithNewPasswordAsync(
        UserIdentifierType userId,
        IPasswordChangeableUser user,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        // Persisted before the account changes (the ResetPasswordHandlerBase order, M240): the store's
        // save must not carry a half-applied account, and a failure here leaves the password as it was.
        await RefreshSessionRevocation
            .RevokeAllAsync(refreshSessions, timeProvider, userId, cancellationToken)
            .ConfigureAwait(false);

        if (twoFactorStore is not null)
        {
            var state = await twoFactorStore.GetAsync(userId, cancellationToken).ConfigureAwait(false);
            if (state is not null && (state.IsTwoFactorEnabled || state.TwoFactorSecret is not null))
            {
                var disabled = await twoFactorStore.DisableAsync(userId, cancellationToken).ConfigureAwait(false);
                if (disabled.IsFailure)
                {
                    return disabled;
                }
            }
        }

        var (newHash, newSalt) = passwordHasher.HashPassword(newPassword);
        return user.ChangePassword(newHash, newSalt);
    }

    /// <inheritdoc />
    public Task ClearFailedAttemptsAsync(string email, CancellationToken cancellationToken = default) =>
        loginProtection.ResetFailedAttemptsAsync(email, clientIpAddress: null, cancellationToken);
}
