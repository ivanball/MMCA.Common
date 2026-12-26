using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth;

/// <content>
/// Sign-in without a password: external login, a redeemed sign-in link, a verified passkey, and the
/// check that guards deleting the last passkey.
/// </content>
public abstract partial class AuthenticationServiceBase<TUser>
{
    /// <inheritdoc />
    /// <remarks>
    /// Abstract: the app implements it (OAuth linking is coupled to its <c>User</c> factory), or refuses
    /// it explicitly when it offers no external sign-in. An implementation hands
    /// <paramref name="twoFactorCode"/>, <paramref name="ipAddress"/> and <paramref name="userAgent"/> to
    /// <see cref="IssueTokensAsync"/>, which runs the second-factor challenge, the lockout check and the
    /// wrong-code count.
    /// </remarks>
    public abstract Task<Result<AuthenticationResponse>> ExternalLoginAsync(
        string loginProvider,
        string providerKey,
        string email,
        string firstName,
        string lastName,
        bool emailVerified,
        string? twoFactorCode,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken = default);

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Runs the gates a password sign-in runs once the credential is proved, in the same order: the
    /// app gate (<see cref="ValidateLoginCandidateAsync"/>, a deactivated account say), then the
    /// second factor. The email-confirmation gate is skipped on purpose: redeeming the link IS the
    /// proof that gate asks for.
    /// </para>
    /// <para>
    /// <b>An account with a second factor is refused, never signed in.</b> The link proves only that
    /// the caller reads the mailbox, so honoring it would let mailbox access alone bypass the factor
    /// the owner enrolled. The challenge runs with no code, which an enrolled account always fails.
    /// </para>
    /// </remarks>
    public async Task<Result<AuthenticationResponse>> SignInVerifiedEmailOwnerAsync(
        UserIdentifierType userId,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        // A service account (ADR-140) has no mailbox to prove; it reads exactly like an unknown account.
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null || user.IsServiceAccount)
        {
            return Result.Failure<AuthenticationResponse>(
                SignInLinks.SignInLinkErrors.InvalidLink(nameof(SignInVerifiedEmailOwnerAsync)));
        }

        var candidateResult = await ValidateLoginCandidateAsync(user, cancellationToken).ConfigureAwait(false);
        if (candidateResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(candidateResult.Errors);
        }

        var secondFactor = await ChallengeSecondFactorAsync(userId, code: null, cancellationToken).ConfigureAwait(false);
        if (secondFactor.IsFailure || secondFactor.Value != TwoFactorOutcome.NotEnrolled)
        {
            return Result.Failure<AuthenticationResponse>(
                SignInLinks.SignInLinkErrors.SecondFactorRequired(nameof(SignInVerifiedEmailOwnerAsync)));
        }

        return await IssueTokensCoreAsync(user, multiFactorMethod: null, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Runs the gates a password sign-in runs once the credential is proved, in the same order: the
    /// app gate (<see cref="ValidateLoginCandidateAsync"/>), then the email confirmation
    /// (<see cref="CheckEmailConfirmed"/>), since a passkey proves the authenticator and says nothing
    /// about the mailbox. It then mints through the same private issuance a
    /// password sign-in uses (<c>IssueTokensCoreAsync</c>, the core of <see cref="IssueTokensAsync"/>),
    /// so the session, the cap and the <c>sid</c> claim are exactly a password sign-in's.
    /// </para>
    /// <para>
    /// <b>No second-factor challenge.</b> A passkey is possession of the authenticator plus its own
    /// user verification, so it satisfies the second factor itself: the token carries
    /// <c>mfa=passkey</c>, and <see cref="RefreshTokenAsync"/> carries it across rotations like
    /// <c>otp</c>.
    /// </para>
    /// </remarks>
    public async Task<Result<AuthenticationResponse>> SignInWithPasskeyAsync(
        UserIdentifierType userId,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        // A service account (ADR-140) never signs in with a passkey; it reads like a vanished account.
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null || user.IsServiceAccount)
        {
            return Result.Failure<AuthenticationResponse>(
                Passkeys.PasskeyErrors.AssertionFailed(nameof(SignInWithPasskeyAsync)));
        }

        var candidateResult = await ValidateLoginCandidateAsync(user, cancellationToken).ConfigureAwait(false);
        if (candidateResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(candidateResult.Errors);
        }

        var confirmationResult = CheckEmailConfirmed(user);
        if (confirmationResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(confirmationResult.Errors);
        }

        return await IssueTokensCoreAsync(user, AuthClaimTypes.MultiFactorMethodPasskey, ipAddress, userAgent, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A stored password hash counts, and so does whatever <see cref="HasExternalLoginAsync"/> reports
    /// (no external login unless the app overrides it). A vanished account answers
    /// <see langword="false"/>.
    /// </remarks>
    public async Task<bool> HasSignInMethodBesidesPasskeysAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return false;
        }

        return user.PasswordHash is { Length: > 0 }
            || await HasExternalLoginAsync(user, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the account has an external (OAuth/OIDC) login it can sign in with. Asked only by
    /// <see cref="HasSignInMethodBesidesPasskeysAsync"/>, before an account's last passkey is deleted.
    /// The default answers <see langword="false"/>; an app whose <c>ExternalLoginAsync</c> links
    /// accounts overrides it (for example <c>user.LoginProvider is not null</c>).
    /// </summary>
    /// <param name="user">The account.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the account has an external login.</returns>
    protected virtual Task<bool> HasExternalLoginAsync(TUser user, CancellationToken cancellationToken) =>
        Task.FromResult(false);
}
