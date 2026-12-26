using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth;

/// <summary>
/// Defines the authentication workflows for the Identity module: login, registration,
/// token refresh, token and session revocation, the device and sign-in lists, external login, and
/// sign-in by a redeemed link or a verified passkey, and the check that an account keeps a sign-in
/// method besides passkeys. Password change is dispatched directly through its
/// command handler at the controller layer, not brokered by this service.
/// </summary>
public interface IAuthenticationService
{
    /// <summary>
    /// Authenticates a user with email and password credentials, opening a new refresh session for
    /// the calling device. Sessions already open on the user's other devices are left alone.
    /// </summary>
    /// <param name="request">Login credentials.</param>
    /// <param name="ipAddress">Optional client IP recorded on the new session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the new session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result containing the authentication tokens, or an error.</returns>
    Task<Result<AuthenticationResponse>> LoginAsync(
        LoginRequest request,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers a new user account and returns authentication tokens. When the host requires a
    /// confirmed address and the new account is unconfirmed, the result is a success carrying
    /// <see cref="RegistrationOutcome.ConfirmationPending"/> and no session is opened.
    /// </summary>
    /// <param name="request">Registration details.</param>
    /// <param name="ipAddress">Optional client IP address, for rate limiting and the new session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the new session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result containing the authentication tokens, or an error.</returns>
    Task<Result<AuthenticationResponse>> RegisterAsync(
        RegisterRequest request,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Exchanges an expired access token and valid refresh token for a new token pair, rotating the
    /// presenting device's session and leaving the user's other sessions untouched.
    /// </summary>
    /// <param name="request">The expired access token and current refresh token.</param>
    /// <param name="ipAddress">Optional client IP recorded on the rotated session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the rotated session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result containing the rotated tokens, or an error.</returns>
    Task<Result<AuthenticationResponse>> RefreshTokenAsync(
        RefreshTokenRequest request,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs one device out: revokes the session behind <paramref name="refreshToken"/>. Passing no
    /// token, or one that names no un-revoked session of this user, revokes every session the user holds,
    /// which is the safe reading of "log me out" from a caller that cannot produce its refresh token.
    /// </summary>
    /// <param name="userId">The user whose session should be revoked.</param>
    /// <param name="refreshToken">The refresh token identifying the device to sign out, if known.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result indicating success or a not-found error.</returns>
    Task<Result> RevokeTokenAsync(
        UserIdentifierType userId,
        string? refreshToken = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs every device out: revokes all of the user's live sessions (a "sign out everywhere"
    /// action, a sign-out with no session id, a sign-in link that claims an unconfirmed account
    /// holding a password, a two-factor change).
    /// </summary>
    /// <param name="userId">The user whose sessions should be revoked.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result indicating success or a not-found error.</returns>
    Task<Result> RevokeAllSessionsAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the user's live sessions: one row per signed-in device with the instant it signed in,
    /// the most recently renewed first, the caller's own device marked. Revoked and expired sessions are left out, so the list is exactly what a
    /// "sign this device out" control can act on.
    /// </summary>
    /// <param name="userId">The user whose devices to list.</param>
    /// <param name="currentSessionId">
    /// The session the calling access token was minted for (its <c>sid</c> claim), used only to set
    /// <see cref="RefreshSessionSummaryResponse.IsCurrent"/>. Pass <see langword="null"/> when the
    /// caller's token carries no <c>sid</c>; no row is then marked current.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The live sessions, the most recently renewed first.</returns>
    Task<Result<IReadOnlyList<RefreshSessionSummaryResponse>>> GetSessionsAsync(
        UserIdentifierType userId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the user's sign-in history: one row per sign-in however often its refresh token rotated,
    /// ended sign-ins included with how they ended, over what the session store retains
    /// (<c>RefreshSessions:RetentionDays</c>, 30 by default) and, when view-as is enabled, one view-as
    /// row per support grant on the account, newest first and capped together at the newest 50.
    /// </summary>
    /// <param name="userId">The user whose sign-ins to list.</param>
    /// <param name="currentSessionId">
    /// The session the calling access token was minted for (its <c>sid</c> claim), used only to set
    /// <see cref="SignInSummaryResponse.IsCurrent"/>; <see langword="null"/> marks no row.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sign-ins, newest first.</returns>
    Task<Result<IReadOnlyList<SignInSummaryResponse>>> GetSignInsAsync(
        UserIdentifierType userId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs one named device out: ends the sign-in the user's session with this identifier belongs to.
    /// </summary>
    /// <remarks>
    /// A session id that is unknown, or that belongs to another account, returns <c>NotFound</c> and
    /// is indistinguishable from the other, so a caller cannot probe for another user's sessions.
    /// A session the device has since rotated away still names it: the live session of the same sign-in
    /// is revoked. When the sign-in has <b>already</b> ended, nothing changes and the answer is
    /// <c>NotFound</c> (<c>Auth.SessionAlreadyRevoked</c>), so a device list can tell the user the
    /// device was already signed out instead of claiming this request signed it out.
    /// </remarks>
    /// <param name="userId">The user the session must belong to.</param>
    /// <param name="sessionId">The session to revoke.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or a not-found error.</returns>
    Task<Result> RevokeSessionByIdAsync(
        UserIdentifierType userId,
        Guid sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Authenticates a user via an external OAuth provider. Finds an existing account by
    /// provider+key or creates a new one from the OAuth claims.
    /// </summary>
    /// <remarks>
    /// <paramref name="emailVerified"/> is the only proof of the address this call receives. An
    /// implementation marks a NEW account's address confirmed, and links the login to an EXISTING
    /// account found by address, only when it is <see langword="true"/>: otherwise a new account starts
    /// unconfirmed, and an existing account with that address is never linked by the address alone.
    /// The member has no default body, and <c>AuthenticationServiceBase</c> declares it abstract, so an
    /// implementation whose signature drifts from this one fails to compile instead of being bypassed.
    /// <para>
    /// An account with a second factor is refused with <c>Authentication.TwoFactorRequired</c>, that error
    /// alone, while <paramref name="twoFactorCode"/> is missing. The OAuth completion then keeps the identity
    /// on the server and calls again with the same identity and the code the user typed. A wrong code is
    /// refused with <c>Authentication.TwoFactorInvalid</c>, a locked account with a
    /// <see cref="ErrorType.TooManyRequests"/> error; both, and a missing code, may be tried again. An
    /// implementation repeats its account checks on that second call: the account may have changed.
    /// </para>
    /// </remarks>
    /// <param name="loginProvider">The OAuth provider name (e.g., "Google", "GitHub").</param>
    /// <param name="providerKey">The provider-specific unique identifier.</param>
    /// <param name="email">Email from OAuth claims.</param>
    /// <param name="firstName">First name from OAuth claims.</param>
    /// <param name="lastName">Last name from OAuth claims.</param>
    /// <param name="emailVerified">
    /// Whether the provider asserted <paramref name="email"/> as verified (its <c>email_verified</c>
    /// claim, as the framework's provider registrations map it); <see langword="false"/> when the
    /// provider asserted nothing.
    /// </param>
    /// <param name="twoFactorCode">The second-factor code the user supplied, or <see langword="null"/> when none was asked for yet.</param>
    /// <param name="ipAddress">The client address of this call: the lockout and the failure count apply to it, and the session records it.</param>
    /// <param name="userAgent">The client user-agent of this call, recorded on the session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result containing the authentication tokens, or an error.</returns>
    Task<Result<AuthenticationResponse>> ExternalLoginAsync(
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

    /// <summary>
    /// Opens a session for an account whose owner has just proved control of its email address by
    /// redeeming a single-use sign-in link (ADR-116). The caller has already spent the token; this
    /// member applies the same account gates a password sign-in does and mints the token pair.
    /// </summary>
    /// <param name="userId">The account the redeemed link resolved to.</param>
    /// <param name="ipAddress">Optional client IP recorded on the session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result containing the authentication tokens, or an error.</returns>
    /// <remarks>
    /// The default rejects, so an implementation that has not adopted sign-in links keeps compiling
    /// and never opens a session through this path.
    /// </remarks>
    Task<Result<AuthenticationResponse>> SignInVerifiedEmailOwnerAsync(
        UserIdentifierType userId,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(Result.Failure<AuthenticationResponse>(
            SignInLinks.SignInLinkErrors.NotSupported(nameof(SignInVerifiedEmailOwnerAsync))));

    /// <summary>
    /// Opens a session for an account whose passkey assertion has just been verified (ADR-139). The
    /// caller has already redeemed the single-use challenge and checked the signature and counter;
    /// this member applies the account gates a password sign-in does and mints the token pair, whose
    /// access token carries <c>mfa=passkey</c>.
    /// </summary>
    /// <param name="userId">The account the passkey belongs to.</param>
    /// <param name="ipAddress">Optional client IP recorded on the session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result containing the authentication tokens, or an error.</returns>
    /// <remarks>
    /// The default rejects, so an implementation that has not adopted passkeys keeps compiling and
    /// never opens a session through this path.
    /// </remarks>
    Task<Result<AuthenticationResponse>> SignInWithPasskeyAsync(
        UserIdentifierType userId,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(Result.Failure<AuthenticationResponse>(
            Passkeys.PasskeyErrors.NotSupported(nameof(SignInWithPasskeyAsync))));

    /// <summary>
    /// Whether the account can still sign in without a passkey: it has a password or an external
    /// login. Asked before the account's last passkey is deleted (ADR-139), so a password-less account
    /// cannot lock itself out.
    /// </summary>
    /// <param name="userId">The account.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when another sign-in method remains.</returns>
    /// <remarks>
    /// The default answers <see langword="false"/>, which keeps the last passkey: refusing a delete is
    /// recoverable, a locked-out account is not.
    /// </remarks>
    Task<bool> HasSignInMethodBesidesPasskeysAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}
