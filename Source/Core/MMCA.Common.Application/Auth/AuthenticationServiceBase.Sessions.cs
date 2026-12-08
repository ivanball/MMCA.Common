using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Extensions;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth;

/// <content>
/// Session lifecycle: token refresh, revocation, the device and sign-in lists, and the token issuance
/// every sign-in path ends in.
/// </content>
public abstract partial class AuthenticationServiceBase<TUser>
{
    /// <inheritdoc />
    public async Task<Result<AuthenticationResponse>> RefreshTokenAsync(
        RefreshTokenRequest request,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        var validationResult = await validators.Refresh.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!validationResult.IsValid)
        {
            return Result.Failure<AuthenticationResponse>(validationResult.ToErrors(nameof(RefreshTokenAsync)));
        }

        // Extract claims from the expired JWT — signature validation still applies,
        // only the lifetime check is skipped.
        var principal = TokenService.GetPrincipalFromExpiredToken(request.AccessToken);
        if (principal is null)
        {
            return Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidToken", "Invalid access token.", nameof(RefreshTokenAsync)));
        }

        // The identifier rides the standard `sub` claim; ClaimsPrincipalExtensions also accepts the
        // NameIdentifier form the bearer handler maps it to, and parses through IParsable so the
        // solution-wide identifier alias can change shape without editing this.
        var userId = principal.GetUserId();
        if (userId is null)
        {
            return Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidToken", "Invalid access token claims.", nameof(RefreshTokenAsync)));
        }

        var user = await Repository.GetByIdAsync(userId.Value, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure<AuthenticationResponse>(CreateRefreshUserMissingError());
        }

        // App gate (e.g. deactivated-account rejection).
        var candidateResult = await ValidateRefreshCandidateAsync(user, cancellationToken).ConfigureAwait(false);
        if (candidateResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(candidateResult.Errors);
        }

        // The step-up the user already performed is carried across the rotation. The claim is read off
        // the presented access token, whose SIGNATURE was validated above (only its lifetime was
        // skipped), so this is the framework's own assertion coming back rather than caller input.
        // Dropping it instead would quietly demote a signed-in session every fifteen minutes and make
        // every role that requires a second factor unreachable without a fresh sign-in.
        _multiFactorMethod = principal.FindMultiFactorMethod();

        // The sign-in instant rides the rotation the same way, and unchanged: a refresh is not a sign-in,
        // so a stolen refresh token cannot make its session look recently signed in (ADR-139). A token
        // with no auth_time (minted before the claim shipped) rotates into one with none.
        _authenticatedAt = principal.FindAuthTime();
        try
        {
            // The issuer resolves the presented token (reuse detection included) and mints the
            // successor's access token through the hook, so the new `sid` follows the rotation.
            return await sessionIssuer.RotateAsync(
                user.Id,
                request.RefreshToken,
                sessionId => CreateAccessTokenForSession(user, sessionId),
                ipAddress,
                userAgent,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _multiFactorMethod = null;
            _authenticatedAt = null;
        }
    }

    /// <inheritdoc />
    public async Task<Result> RevokeTokenAsync(
        UserIdentifierType userId,
        string? refreshToken = null,
        CancellationToken cancellationToken = default)
    {
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(Error.NotFound.WithSource(nameof(RevokeTokenAsync)).WithTarget(typeof(TUser).Name));
        }

        await sessionIssuer.SignOutAsync(userId, refreshToken, cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> RevokeAllSessionsAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(Error.NotFound.WithSource(nameof(RevokeAllSessionsAsync)).WithTarget(typeof(TUser).Name));
        }

        await sessionIssuer.SignOutEverywhereAsync(userId, cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    /// <inheritdoc />
    /// <remarks>No user lookup is involved, so a list is one query (see <see cref="IAuthSessionIssuer.ListActiveAsync"/>).</remarks>
    public async Task<Result<IReadOnlyList<RefreshSessionSummaryResponse>>> GetSessionsAsync(
        UserIdentifierType userId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default)
    {
        var summaries = await sessionIssuer.ListActiveAsync(userId, currentSessionId, cancellationToken).ConfigureAwait(false);

        return Result.Success(summaries);
    }

    /// <inheritdoc />
    /// <remarks>No user lookup is involved, so a history is one query (see <see cref="IAuthSessionIssuer.ListSignInsAsync"/>).</remarks>
    public async Task<Result<IReadOnlyList<SignInSummaryResponse>>> GetSignInsAsync(
        UserIdentifierType userId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default)
    {
        var signIns = await sessionIssuer.ListSignInsAsync(userId, currentSessionId, cancellationToken).ConfigureAwait(false);

        return Result.Success(signIns);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Ownership is checked by the issuer's store query, so another account's session id and an id
    /// that never existed produce the same <c>NotFound</c> (see
    /// <see cref="IAuthSessionIssuer.RevokeSessionAsync"/>).
    /// </remarks>
    public Task<Result> RevokeSessionByIdAsync(
        UserIdentifierType userId,
        Guid sessionId,
        CancellationToken cancellationToken = default) =>
        sessionIssuer.RevokeSessionAsync(userId, sessionId, cancellationToken);

    /// <summary>
    /// Opens a refresh session for the user, persists it, and returns the token-pair response. Shared
    /// by the login/registration flows and reusable by app-level flows (e.g. external login). The
    /// user's other sessions are untouched, except for the oldest one when the per-user cap is full.
    /// <para>
    /// <b>Never for a service account.</b> A machine client's service account (ADR-140,
    /// <see cref="IAuthUser.IsServiceAccount"/>) obtains tokens only through the client credentials
    /// grant, which opens no session. Every interactive sign-in mints through the private issuance core
    /// this method ends in: app-level flows (external login) through this method, the framework's own
    /// sign-ins (password, registration, sign-in link, passkey) directly. The service-account refusal
    /// lives in that core, so it is the backstop behind the earlier, path-specific ones on every path.
    /// </para>
    /// <para>
    /// <b>An enrolled second factor is honored.</b> This is the issuance an app-level sign-in that
    /// proves no factor (external login) mints through, so it runs the second-factor challenge
    /// (<see cref="ChallengeSecondFactorAsync"/>) with no code first, exactly as
    /// <see cref="SignInVerifiedEmailOwnerAsync"/> does: an account with an enrolled factor is refused
    /// with <c>Authentication.TwoFactorRequired</c> and no session is opened. With no
    /// <see cref="ITwoFactorAuthenticator"/> the challenge answers <see cref="TwoFactorOutcome.NotEnrolled"/>
    /// at no cost, so a host that has not adopted two-factor is unaffected.
    /// </para>
    /// </summary>
    /// <param name="user">The authenticated user.</param>
    /// <param name="ipAddress">Optional client IP recorded on the new session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the new session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The token pair, or the refusal.</returns>
    protected async Task<Result<AuthenticationResponse>> IssueTokensAsync(
        TUser user,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.IsServiceAccount)
        {
            var secondFactor = await ChallengeSecondFactorAsync(user.Id, code: null, cancellationToken).ConfigureAwait(false);
            if (secondFactor.IsFailure)
            {
                return Result.Failure<AuthenticationResponse>(secondFactor.Errors);
            }

            if (secondFactor.Value != TwoFactorOutcome.NotEnrolled)
            {
                return Result.Failure<AuthenticationResponse>(TwoFactorErrors.TwoFactorRequired(nameof(IssueTokensAsync)));
            }
        }

        return await IssueTokensCoreAsync(user, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The issuance itself, for the framework's own sign-in paths that have already settled the
    /// second factor for this request (password sign-in, registration of a new account, a sign-in
    /// link, a passkey). Refuses a service account.
    /// </summary>
    /// <param name="user">The authenticated user.</param>
    /// <param name="ipAddress">Optional client IP recorded on the new session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the new session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The token pair, or the service-account refusal.</returns>
    private Task<Result<AuthenticationResponse>> IssueTokensCoreAsync(
        TUser user,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        if (user.IsServiceAccount)
        {
            return Task.FromResult(Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidCredentials", "Invalid email or password.", nameof(IssueTokensAsync))));
        }

        return sessionIssuer.IssueAsync(
            user.Id,
            sessionId => CreateAccessTokenForSession(user, sessionId),
            ipAddress,
            userAgent,
            cancellationToken);
    }

    /// <summary>
    /// Mints the access token for a specific refresh session, so the token can name the device it
    /// belongs to (the standard <c>sid</c> claim).
    /// </summary>
    /// <remarks>
    /// The default stamps the claim without the app hook participating: the issuer arms
    /// <see cref="TokenService"/> for the duration of the <see cref="CreateAccessToken"/> call
    /// (<see cref="IAuthSessionIssuer.MintForSession(Guid, string?, DateTimeOffset?, Func{string})"/>), and the wrapper appends <c>sid</c>, plus
    /// <c>mfa</c> when this request verified a second factor and <c>auth_time</c> (the sign-in instant, carried
    /// over unchanged on a refresh), to whatever claim set the app passed.
    /// Doing it there rather than by changing <see cref="CreateAccessToken"/>'s signature is what makes
    /// the claims additive: every existing subclass keeps compiling and emits them with no edit.
    /// Override this method instead of relying on the wrapper if an app mints from its own
    /// token-service reference.
    /// </remarks>
    /// <param name="user">The authenticated user.</param>
    /// <param name="sessionId">The refresh session the token is being minted for.</param>
    /// <returns>The signed access token.</returns>
    protected virtual string CreateAccessTokenForSession(TUser user, Guid sessionId) =>
        sessionIssuer.MintForSession(sessionId, _multiFactorMethod, _authenticatedAt, () => CreateAccessToken(user));
}
