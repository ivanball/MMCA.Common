using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth.Sessions;

/// <summary>
/// Issues, rotates and revokes the access/refresh token pair behind a signed-in device: it owns the
/// multi-device <c>RefreshSession</c> rows (hashed at rest), the BR-205 rotation with BR-206 reuse
/// detection, the per-user live-session cap, and the <c>sid</c>, <c>mfa</c> and <c>auth_time</c>
/// claims stamped on the access token minted for a session.
/// </summary>
/// <remarks>
/// <para>
/// It decides nothing about WHO may sign in: credentials, lockout, second factor and the app's own
/// gates stay with <c>AuthenticationServiceBase</c>, which calls this once a caller has been proved.
/// The access token's claim set also stays with the app; the issuer takes it as a callback
/// (<c>mintAccessToken</c>) because the session id the token must carry only exists once the
/// session has been opened or rotated.
/// </para>
/// <para>
/// Scoped, like the session store it writes through, so a sign-in and its session insert share the
/// request's unit of work.
/// </para>
/// </remarks>
public interface IAuthSessionIssuer
{
    /// <summary>
    /// The token service an app mints access tokens through. While the issuer is minting for a
    /// session (<see cref="MintForSession(Guid, string?, DateTimeOffset?, Func{string})"/>), this instance appends that session's <c>sid</c> claim,
    /// the <c>mfa</c> claim when a second factor verified, and the <c>auth_time</c> claim when a sign-in
    /// instant is armed, to whatever claim set the app passes; at
    /// any other time it is the plain registered <see cref="ITokenService"/>.
    /// </summary>
    ITokenService TokenService { get; }

    /// <summary>
    /// Opens a new refresh session for the user (evicting the oldest live one when the per-user cap
    /// is full), persists it, and returns the token pair. The user's other sessions are untouched.
    /// </summary>
    /// <param name="userId">The authenticated user.</param>
    /// <param name="mintAccessToken">Mints the access token for the new session's id.</param>
    /// <param name="ipAddress">Optional client IP recorded on the session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The token pair, or the failure that prevented the session from opening.</returns>
    Task<Result<AuthenticationResponse>> IssueAsync(
        UserIdentifierType userId,
        Func<Guid, string> mintAccessToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken);

    /// <summary>
    /// Rotates the session behind a presented refresh token (BR-205): revokes it, links it to a new
    /// successor session and returns the successor's token pair. An unknown or expired token fails
    /// alone, and so does a token whose session was revoked by a sign-out, evicted by the session
    /// cap or already flagged as reuse (that device simply lost its session). A token that was already
    /// rotated, or one a concurrent request rotated first, is the BR-206 reuse signal and revokes
    /// every live session the user holds; a revoked row with any other or no recorded reason is
    /// treated as reuse too. Two carve-outs: a token rotated within
    /// <see cref="RefreshSessionSettings.ReuseGraceSeconds"/> is answered <c>409 Conflict</c>
    /// (<c>Auth.RefreshSuperseded</c>) with nothing revoked, and with
    /// <see cref="RefreshSessionSettings.LostResponseRecoveryMinutes"/> set a never-presented live
    /// successor is rotated in the presented token's place (or, when a sibling request presenting the
    /// same stale token recovered it within the grace, the answer is the same <c>409</c>). Every other
    /// rejection carries the same <c>Auth.InvalidRefreshToken</c> error.
    /// </summary>
    /// <param name="userId">The user the presented access token names.</param>
    /// <param name="refreshToken">The presented plaintext refresh token.</param>
    /// <param name="mintAccessToken">Mints the access token for the successor session's id.</param>
    /// <param name="ipAddress">Optional client IP recorded on the successor.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the successor.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The successor token pair, or the refresh rejection.</returns>
    Task<Result<AuthenticationResponse>> RotateAsync(
        UserIdentifierType userId,
        string refreshToken,
        Func<Guid, string> mintAccessToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken);

    /// <summary>
    /// Runs <paramref name="mintAccessToken"/> with <see cref="TokenService"/> armed to stamp the
    /// session's <c>sid</c> claim and, when not null, the <c>mfa</c> claim. Equivalent to the overload
    /// below with no <c>authenticatedAt</c>, so inside <see cref="IssueAsync"/> it stamps that sign-in's
    /// <c>auth_time</c> too.
    /// </summary>
    /// <param name="sessionId">The refresh session the token is being minted for.</param>
    /// <param name="multiFactorMethod">The second-factor method that verified, or null for none.</param>
    /// <param name="mintAccessToken">Mints the token through <see cref="TokenService"/>.</param>
    /// <returns>The signed access token.</returns>
    string MintForSession(Guid sessionId, string? multiFactorMethod, Func<string> mintAccessToken);

    /// <summary>
    /// Runs <paramref name="mintAccessToken"/> like <see cref="MintForSession(Guid, string?, Func{string})"/>,
    /// also stamping the <c>auth_time</c> claim: <paramref name="authenticatedAt"/> when given (a refresh
    /// carrying the presented token's sign-in instant over unchanged), otherwise the instant of the sign-in
    /// <see cref="IssueAsync"/> is opening, and none outside it.
    /// </summary>
    /// <param name="sessionId">The refresh session the token is being minted for.</param>
    /// <param name="multiFactorMethod">The second-factor method that verified, or null for none.</param>
    /// <param name="authenticatedAt">The sign-in instant to carry over, or null.</param>
    /// <param name="mintAccessToken">Mints the token through <see cref="TokenService"/>.</param>
    /// <returns>The signed access token.</returns>
    /// <remarks>
    /// An implementation that mints no <c>auth_time</c> leaves passkey registration and two-factor
    /// enrollment (which require one) refused on its host, so every implementation stamps it.
    /// </remarks>
    string MintForSession(Guid sessionId, string? multiFactorMethod, DateTimeOffset? authenticatedAt, Func<string> mintAccessToken);

    /// <summary>
    /// Signs one device out: revokes the live session behind <paramref name="refreshToken"/> when it
    /// belongs to the user. When the token is absent or identifies no live session of this user, the
    /// device cannot be identified and every live session is revoked instead.
    /// </summary>
    /// <param name="userId">The signed-in user.</param>
    /// <param name="refreshToken">The device's refresh token, if the caller presented one.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once the revocation is saved.</returns>
    Task SignOutAsync(UserIdentifierType userId, string? refreshToken, CancellationToken cancellationToken);

    /// <summary>
    /// Signs one device out by its refresh token alone: revokes the session whose token hash matches
    /// <paramref name="refreshToken"/> when that session is live. Possession of the token is the only
    /// proof, so nothing else is ever revoked: an empty, unknown or already-revoked token is a no-op,
    /// never a fall-back to the user's other sessions (contrast <see cref="SignOutAsync"/>).
    /// </summary>
    /// <param name="refreshToken">The device's refresh token, if the caller presented one.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once any revocation is saved.</returns>
    Task SignOutByRefreshTokenAsync(string? refreshToken, CancellationToken cancellationToken);

    /// <summary>Revokes every live session the user holds and saves.</summary>
    /// <param name="userId">The signed-in user.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once the revocation is saved.</returns>
    Task SignOutEverywhereAsync(UserIdentifierType userId, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the user's live sessions, newest first. Expired-but-unrevoked rows are left out, since a
    /// device list must not offer a device that can no longer authenticate.
    /// </summary>
    /// <param name="userId">The signed-in user.</param>
    /// <param name="currentSessionId">The caller's own session id, flagged in the result, or null.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The live sessions.</returns>
    Task<IReadOnlyList<RefreshSessionSummaryResponse>> ListActiveAsync(
        UserIdentifierType userId,
        Guid? currentSessionId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists the user's sign-in history: one row per sign-in (a rotation chain, however many times it
    /// rotated), live and ended alike, each with how it ended. Covers what the store retains
    /// (<see cref="RefreshSessionSettings.RetentionDays"/>), plus, when view-as is enabled, one view-as
    /// row per support grant on the account, merged newest first and capped together at the newest 50.
    /// </summary>
    /// <param name="userId">The user whose sign-ins to list.</param>
    /// <param name="currentSessionId">The caller's own session id, which flags its sign-in, or null.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sign-ins, newest first.</returns>
    Task<IReadOnlyList<SignInSummaryResponse>> ListSignInsAsync(
        UserIdentifierType userId,
        Guid? currentSessionId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Signs one of the user's devices out by session id: ends the sign-in the session belongs to, so
    /// an id the device has since rotated away still revokes the session it lives on in. Another
    /// account's session id and an id that never existed both answer <c>Auth.SessionNotFound</c>; a
    /// session whose sign-in already ended writes nothing and answers the not-found failure
    /// <c>Auth.SessionAlreadyRevoked</c>, so the client can say the device was already signed out.
    /// </summary>
    /// <param name="userId">The signed-in user.</param>
    /// <param name="sessionId">The session to revoke.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the not-found failure.</returns>
    Task<Result> RevokeSessionAsync(UserIdentifierType userId, Guid sessionId, CancellationToken cancellationToken);

    /// <summary>
    /// Records the device metadata a native client reported on one of the user's sessions (the
    /// caller's own, named by its access token's <c>sid</c> claim), replacing what was recorded before,
    /// and saves. Rotation carries it to every successor. A session id of another account, one that
    /// never existed, and one that is revoked or expired all answer <c>Auth.SessionNotFound</c> and write
    /// nothing: only a live session can be described.
    /// </summary>
    /// <param name="userId">The signed-in user.</param>
    /// <param name="sessionId">The session to describe.</param>
    /// <param name="device">The reported metadata.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the not-found failure.</returns>
    Task<Result> RecordDeviceAsync(
        UserIdentifierType userId,
        Guid sessionId,
        DeviceMetadata device,
        CancellationToken cancellationToken);
}
