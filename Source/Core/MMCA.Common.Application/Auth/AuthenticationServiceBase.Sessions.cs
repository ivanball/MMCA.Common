using System.Security.Claims;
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
        var principal = sessionIssuer.TokenService.GetPrincipalFromExpiredToken(request.AccessToken);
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
        var multiFactorMethod = principal.FindMultiFactorMethod();

        // The sign-in instant rides the rotation the same way, and unchanged: a refresh is not a sign-in,
        // so a stolen refresh token cannot make its session look recently signed in (ADR-139). A token
        // with no auth_time (minted before the claim shipped) rotates into one with none.
        var authenticatedAt = principal.FindAuthTime();
        var displayName = await GetDisplayNameAsync(user, cancellationToken).ConfigureAwait(false);

        // The issuer resolves the presented token (reuse detection included) and mints the
        // successor's access token through the hook, so the new `sid` follows the rotation.
        return await sessionIssuer.RotateAsync(
            user.Id,
            request.RefreshToken,
            sessionId => CreateAccessToken(user, new AccessTokenContext(sessionId, displayName, multiFactorMethod, authenticatedAt)),
            ipAddress,
            userAgent,
            cancellationToken).ConfigureAwait(false);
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
    /// <remarks>No user lookup is involved, so a list reads sessions only (see <see cref="IAuthSessionIssuer.ListActiveAsync"/>).</remarks>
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
    /// (<see cref="ChallengeSecondFactorAsync"/>) first. With no code, an account with an enrolled factor
    /// is refused with <c>Authentication.TwoFactorRequired</c>, no session is opened and nothing is
    /// counted. With a code, the challenge runs as in a password sign-in: a locked account is refused
    /// before the code is looked at, a wrong code counts against the account, a right one clears the
    /// count, and the token's <c>mfa</c> claim names the factor that verified. With no
    /// <see cref="ITwoFactorAuthenticator"/> the challenge answers <see cref="TwoFactorOutcome.NotEnrolled"/>
    /// at no cost, so a host that has not adopted two-factor is unaffected.
    /// </para>
    /// </summary>
    /// <param name="user">The authenticated user.</param>
    /// <param name="twoFactorCode">The second-factor code the user supplied, or <see langword="null"/> for none.</param>
    /// <param name="ipAddress">The client IP: the lockout and the wrong-code count apply to its network, and the new session records it.</param>
    /// <param name="userAgent">The client user-agent recorded on the new session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The token pair, or the refusal.</returns>
    protected async Task<Result<AuthenticationResponse>> IssueTokensAsync(
        TUser user,
        string? twoFactorCode,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        // The issuance refuses a service account, so no challenge runs for one.
        if (user.IsServiceAccount)
        {
            return await IssueTokensCoreAsync(user, multiFactorMethod: null, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
        }

        var secondFactor = string.IsNullOrWhiteSpace(twoFactorCode)
            ? await ChallengeWithoutCodeAsync(user, cancellationToken).ConfigureAwait(false)
            : await ChallengeWithCodeAsync(user, twoFactorCode, ipAddress, cancellationToken).ConfigureAwait(false);

        return secondFactor.IsFailure
            ? Result.Failure<AuthenticationResponse>(secondFactor.Errors)
            : await IssueTokensCoreAsync(user, MultiFactorMethodFor(secondFactor.Value), ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The issuance itself, for the framework's own sign-in paths that have already settled the
    /// second factor for this request (password sign-in, registration of a new account, a sign-in
    /// link, a passkey). Refuses a service account.
    /// </summary>
    /// <param name="user">The authenticated user.</param>
    /// <param name="multiFactorMethod">The second-factor method that verified for this request, or null for none.</param>
    /// <param name="ipAddress">Optional client IP recorded on the new session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the new session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The token pair, or the service-account refusal.</returns>
    private async Task<Result<AuthenticationResponse>> IssueTokensCoreAsync(
        TUser user,
        string? multiFactorMethod,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        if (user.IsServiceAccount)
        {
            return Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidCredentials", "Invalid email or password.", nameof(IssueTokensAsync)));
        }

        var displayName = await GetDisplayNameAsync(user, cancellationToken).ConfigureAwait(false);

        return await sessionIssuer.IssueAsync(
            user.Id,
            (sessionId, signedInAt) => CreateAccessToken(user, new AccessTokenContext(sessionId, displayName, multiFactorMethod, signedInAt)),
            ipAddress,
            userAgent,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Mints an access token for the user's address, with the display name and the session claims
    /// (<c>sid</c>, <c>mfa</c>, <c>auth_time</c>) of <paramref name="context"/> beside the app's own claims.
    /// This class exposes no token service, so an app that mints here cannot leave those claims out.
    /// </summary>
    /// <param name="user">The user the token is minted from.</param>
    /// <param name="role">The user's role, as the app names it.</param>
    /// <param name="context">The context <see cref="CreateAccessToken"/> was given.</param>
    /// <param name="additionalClaims">The app's own claims, if any.</param>
    /// <returns>The signed access token.</returns>
    protected string MintAccessToken(
        TUser user,
        string role,
        AccessTokenContext context,
        IEnumerable<Claim>? additionalClaims = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(context);

        return sessionIssuer.TokenService.GenerateAccessToken(
            user.Id,
            user.Email.Value,
            role,
            context.DisplayName,
            [.. additionalClaims ?? [], .. context.ToClaims()]);
    }
}
