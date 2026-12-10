using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Auth;

/// <content>
/// The gates a sign-in passes once the caller is proved: email confirmation, the second-factor
/// challenge, and the app's candidate checks.
/// </content>
public abstract partial class AuthenticationServiceBase<TUser>
{
    /// <summary>
    /// The email-confirmation sign-in gate. Off unless the host both supplied
    /// <see cref="EmailConfirmationSettings"/> with <c>RequireConfirmedEmail</c> set AND the app's
    /// <c>User</c> implements <see cref="IEmailConfirmableUser"/>, so adopting the token workflow
    /// without flipping the flag changes nothing about who can sign in.
    /// </summary>
    /// <param name="untrackedUser">The candidate whose password has just been proved.</param>
    /// <returns>A success result, or the <c>Authentication.EmailNotConfirmed</c> failure.</returns>
    protected virtual Result CheckEmailConfirmed(TUser untrackedUser)
    {
        if (emailConfirmationSettings?.Value.RequireConfirmedEmail != true)
        {
            return Result.Success();
        }

        return untrackedUser is IEmailConfirmableUser { IsEmailConfirmed: false }
            ? Result.Failure(EmailConfirmationErrors.EmailNotConfirmed(nameof(LoginAsync)))
            : Result.Success();
    }

    /// <summary>
    /// Runs the second-factor challenge for a candidate whose password has just been proved.
    /// </summary>
    /// <remarks>
    /// The authenticator is the constructor's <c>twoFactor</c> argument when one was passed, otherwise
    /// the one <see cref="AuthenticationValidators.TwoFactor"/> carries (set when the host called
    /// <c>AddTwoFactorAuthentication</c>). With neither there is no challenge and no extra query: the
    /// method answers <see cref="TwoFactorOutcome.NotEnrolled"/> outright, which is what keeps the
    /// feature free for an app that has not adopted it.
    /// </remarks>
    /// <param name="userId">The candidate account.</param>
    /// <param name="code">The second-factor code the caller supplied, if any.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How the challenge was satisfied, or the two-factor failure.</returns>
    protected virtual Task<Result<TwoFactorOutcome>> ChallengeSecondFactorAsync(
        UserIdentifierType userId,
        string? code,
        CancellationToken cancellationToken) =>
        (twoFactor ?? validators.TwoFactor) is not { } authenticator
            ? Task.FromResult(Result.Success(TwoFactorOutcome.NotEnrolled))
            : authenticator.ChallengeAsync(userId, code, cancellationToken);

    /// <summary>
    /// Runs the second-factor challenge and counts a wrong code against the account exactly like a
    /// wrong password, so the lockout at the top of <see cref="LoginAsync"/> throttles code guessing
    /// per account. A missing code (<see cref="TwoFactorErrors.TwoFactorRequiredCode"/>) is the
    /// ordinary first leg of the challenge and is not counted.
    /// </summary>
    /// <param name="userId">The account that passed the password check.</param>
    /// <param name="request">The login request (email for the counter, the presented code).</param>
    /// <param name="ipAddress">The client's address, which scopes the counter to its network.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The challenge result, unchanged.</returns>
    private async Task<Result<TwoFactorOutcome>> ChallengeSecondFactorCountingFailuresAsync(
        UserIdentifierType userId,
        LoginRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        var secondFactor = await ChallengeSecondFactorAsync(userId, request.TwoFactorCode, cancellationToken)
            .ConfigureAwait(false);
        if (secondFactor.IsFailure && secondFactor.Errors.Any(e => e.Code == TwoFactorErrors.TwoFactorInvalidCode))
        {
            await loginProtection.IncrementFailedAttemptsAsync(request.Email, ipAddress, cancellationToken).ConfigureAwait(false);
        }

        return secondFactor;
    }

    /// <summary>
    /// Maps a challenge outcome onto the value the <c>mfa</c> claim carries, or null when nothing was
    /// challenged and the token should carry no claim at all.
    /// </summary>
    /// <param name="outcome">How the challenge was satisfied.</param>
    /// <returns>The claim value, or <see langword="null"/>.</returns>
    private static string? MultiFactorMethodFor(TwoFactorOutcome outcome) => outcome switch
    {
        TwoFactorOutcome.VerifiedTotp => AuthClaimTypes.MultiFactorMethodTotp,
        TwoFactorOutcome.VerifiedRecoveryCode => AuthClaimTypes.MultiFactorMethodRecoveryCode,
        TwoFactorOutcome.NotEnrolled => null,

        // An outcome this method has not been taught about must not silently mint an mfa claim: an
        // unknown value means the enum grew and this map did not.
        _ => null,
    };

    /// <summary>Extra login gate on the untracked candidate (default: none). Failures are returned as-is.</summary>
    protected virtual Task<Result> ValidateLoginCandidateAsync(TUser untrackedUser, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success());

    /// <summary>Extra refresh gate on the fetched user (default: none). Failures are returned as-is.</summary>
    protected virtual Task<Result> ValidateRefreshCandidateAsync(TUser user, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success());
}
