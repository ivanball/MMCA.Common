using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth.Sessions;

/// <summary>
/// The framework's <see cref="IAuthSessionIssuer"/>: multi-device refresh sessions, hashed at rest.
/// </summary>
/// <remarks>
/// <para>
/// Every issue opens its own <see cref="RefreshSession"/>, so signing in on a second device leaves the
/// first device signed in, and the store holds only <see cref="RefreshSession.HashToken"/> digests.
/// Rotation revokes the presented session and links it to its successor; presenting an
/// already-rotated token lands on that revoked row, which is the reuse signal that revokes the user's
/// whole live family (BR-206). Two requests presenting the same live token at the same instant are
/// covered by the same rule: the rotation is claimed atomically through
/// <see cref="IRefreshSessionStore.TryRotateAsync"/>, and the request that loses the claim is never
/// handed a second successor. Both paths share one carve-out: a token rotated less than
/// <see cref="RefreshSessionSettings.ReuseGraceSeconds"/> ago (default 10) is a rotation race between
/// sibling requests, answered <c>409 Conflict</c> (<c>Auth.RefreshSuperseded</c>) with nothing revoked;
/// past the grace it is a replay, unless lost-response recovery is configured
/// (<see cref="RefreshSessionSettings.LostResponseRecoveryMinutes"/>, off by default) and the presented
/// row's successor was never presented, in which case the successor is rotated in its place. An expired session is not a reuse signal and fails alone. A per-user cap (<see cref="RefreshSessionSettings.MaxActiveSessionsPerUser"/>)
/// evicts the oldest live session on a new sign-in so one account cannot grow the table without bound.
/// </para>
/// <para>
/// Lifetimes come from the token service (<c>Jwt:AccessTokenExpirationMinutes</c>,
/// <c>Jwt:RefreshTokenExpirationDays</c>) so the expiry reported to clients matches the JWT's actual
/// <c>exp</c>; a non-positive value falls back to the BR-205 defaults of 15 minutes and 7 days. A host
/// that binds <c>JwtSettings</c> through <c>AddCommonAuthentication</c> fails startup on such a value,
/// so the fallback covers test doubles and token services configured outside that binding.
/// </para>
/// </remarks>
/// <param name="tokenService">Mints access and refresh tokens.</param>
/// <param name="refreshSessions">The multi-device refresh-session store.</param>
/// <param name="refreshSessionSettings">Refresh-session options, including the per-user cap.</param>
/// <param name="timeProvider">The clock every session instant is stamped from.</param>
/// <param name="logger">
/// Logs each lost-response recovery (<see cref="RefreshSessionSettings.LostResponseRecoveryMinutes"/>)
/// and each reuse-detection family revocation (BR-206); optional.
/// </param>
/// <param name="viewAsGrants">
/// The view-as grant store (ADR-137), read so the account holder's own sign-in history shows each
/// time support viewed the account; optional, and an empty read while view-as is disabled.
/// </param>
public sealed partial class AuthSessionIssuer(
    ITokenService tokenService,
    IRefreshSessionStore refreshSessions,
    IOptions<RefreshSessionSettings> refreshSessionSettings,
    TimeProvider timeProvider,
    ILogger<AuthSessionIssuer>? logger = null,
    ViewAs.IViewAsGrantStore? viewAsGrants = null) : IAuthSessionIssuer
{
    /// <summary>
    /// The token service handed to callers, wrapped so that a token minted while a session is being
    /// opened or rotated carries that session's <c>sid</c> claim without the app's claim code knowing
    /// it exists.
    /// </summary>
    private readonly SessionStampingTokenService _sessionStampingTokenService = new(tokenService);

    /// <summary>
    /// The instant of the sign-in <see cref="IssueAsync"/> is opening a session for, armed only while
    /// it mints that session's first access token, so the token carries it as <c>auth_time</c>. A plain
    /// field for the reason the session arming is one (see <see cref="MintForSession(Guid, string?, Func{string})"/>).
    /// </summary>
    private DateTimeOffset? _signInInstant;

    /// <inheritdoc />
    public ITokenService TokenService => _sessionStampingTokenService;

    private TimeSpan AccessTokenLifetime =>
        tokenService.AccessTokenLifetime > TimeSpan.Zero ? tokenService.AccessTokenLifetime : TimeSpan.FromMinutes(15);

    private TimeSpan RefreshTokenLifetime =>
        tokenService.RefreshTokenLifetime > TimeSpan.Zero ? tokenService.RefreshTokenLifetime : TimeSpan.FromDays(7);

    /// <inheritdoc />
    public async Task<Result<AuthenticationResponse>> IssueAsync(
        UserIdentifierType userId,
        Func<Guid, string> mintAccessToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mintAccessToken);

        var now = timeProvider.GetUtcNow().UtcDateTime;

        // The session is opened BEFORE the access token is minted, because the token carries the
        // session's id in its `sid` claim and a session only has an id once it has been created.
        var opened = await OpenSessionAsync(userId, now, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
        if (!opened.TryGetValue(out var issued))
        {
            return Result.Failure<AuthenticationResponse>(opened.Errors);
        }

        await refreshSessions.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Opening a session IS an interactive sign-in (rotation goes through RotateAsync), so the token
        // minted here carries this instant as its auth_time, and every refresh carries it over.
        _signInInstant = new DateTimeOffset(now, TimeSpan.Zero);
        try
        {
            return Result.Success(new AuthenticationResponse(
                mintAccessToken(issued.SessionId),
                issued.RefreshToken,
                now.Add(AccessTokenLifetime)));
        }
        finally
        {
            _signInInstant = null;
        }
    }

    /// <inheritdoc />
    public async Task<Result<AuthenticationResponse>> RotateAsync(
        UserIdentifierType userId,
        string refreshToken,
        Func<Guid, string> mintAccessToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mintAccessToken);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var sessionResult = await ResolveRotatableSessionAsync(userId, refreshToken, now, cancellationToken)
            .ConfigureAwait(false);

        if (!sessionResult.TryGetValue(out var session))
        {
            return Result.Failure<AuthenticationResponse>(sessionResult.Errors);
        }

        var rotated = await RotateSessionAsync(session, userId, now, ipAddress, userAgent, cancellationToken)
            .ConfigureAwait(false);
        if (!rotated.TryGetValue(out var successor))
        {
            return Result.Failure<AuthenticationResponse>(rotated.Errors);
        }

        // The successor session is a NEW row with a new id, so the access token handed back carries a
        // new `sid` too: a client's current-device marker follows the rotation instead of pointing at
        // the session the rotation just revoked.
        return Result.Success(new AuthenticationResponse(
            mintAccessToken(successor.SessionId),
            successor.RefreshToken,
            now.Add(AccessTokenLifetime)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// The arming is a plain field because this issuer is resolved per request (scoped, like the store
    /// it saves through) and one request mints one token at a time.
    /// </remarks>
    public string MintForSession(Guid sessionId, string? multiFactorMethod, Func<string> mintAccessToken) =>
        MintForSession(sessionId, multiFactorMethod, authenticatedAt: null, mintAccessToken);

    /// <inheritdoc />
    /// <remarks>
    /// A null <paramref name="authenticatedAt"/> stamps the instant of the sign-in
    /// <see cref="IssueAsync"/> is opening, and nothing outside it (a rotation whose presented token
    /// carried no <c>auth_time</c> mints none, rather than inventing a sign-in).
    /// </remarks>
    public string MintForSession(Guid sessionId, string? multiFactorMethod, DateTimeOffset? authenticatedAt, Func<string> mintAccessToken)
    {
        ArgumentNullException.ThrowIfNull(mintAccessToken);

        _sessionStampingTokenService.CurrentSessionId = sessionId;
        _sessionStampingTokenService.CurrentMultiFactorMethod = multiFactorMethod;
        _sessionStampingTokenService.CurrentAuthTime = authenticatedAt ?? _signInInstant;
        try
        {
            return mintAccessToken();
        }
        finally
        {
            _sessionStampingTokenService.CurrentSessionId = null;
            _sessionStampingTokenService.CurrentMultiFactorMethod = null;
            _sessionStampingTokenService.CurrentAuthTime = null;
        }
    }

    /// <inheritdoc />
    public async Task SignOutAsync(UserIdentifierType userId, string? refreshToken, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            var session = await refreshSessions
                .FindByTokenHashAsync(RefreshSession.HashToken(refreshToken), cancellationToken)
                .ConfigureAwait(false);

            // Only a live session of this user's identifies the device to sign out. Anything else
            // (unknown token, another account's token, an already-revoked row) leaves the caller
            // unidentifiable, so the request degrades to signing every device out rather than
            // reporting success for a revocation that reached nothing.
            if (session is not null
                && EqualityComparer<UserIdentifierType>.Default.Equals(session.UserId, userId)
                && !session.IsRevoked)
            {
                session.Revoke(now, RefreshSession.ReasonSignedOut);
                await refreshSessions.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await RevokeLiveSessionsAsync(userId, RefreshSession.ReasonSignedOut, now, cancellationToken).ConfigureAwait(false);
        await refreshSessions.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SignOutByRefreshTokenAsync(string? refreshToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return;
        }

        var session = await refreshSessions
            .FindByTokenHashAsync(RefreshSession.HashToken(refreshToken), cancellationToken)
            .ConfigureAwait(false);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        // The token is the only proof the anonymous caller holds, so only the one live session it
        // names is revoked. A miss is a no-op, never a fall-back to the user's other sessions, and a
        // revoked row is left alone so this path is never a reuse signal.
        if (session is null || !session.IsActiveAt(now))
        {
            return;
        }

        session.Revoke(now, RefreshSession.ReasonSignedOut);
        await refreshSessions.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SignOutEverywhereAsync(UserIdentifierType userId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await RevokeLiveSessionsAsync(userId, RefreshSession.ReasonSignedOut, now, cancellationToken).ConfigureAwait(false);
        await refreshSessions.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads through the same "un-revoked sessions for this user" query the cap and family revocation
    /// use, then drops the expired ones in memory: the store returns expired-but-unrevoked rows on
    /// purpose (they still occupy a row against the table). No user lookup is involved, so a list is
    /// one query.
    /// </remarks>
    public async Task<IReadOnlyList<RefreshSessionSummaryResponse>> ListActiveAsync(
        UserIdentifierType userId,
        Guid? currentSessionId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var sessions = await refreshSessions.GetUnrevokedByUserAsync(userId, cancellationToken).ConfigureAwait(false);

        return
        [
            .. sessions
                .Where(s => s.IsActiveAt(now))
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id)
                .Select(s => new RefreshSessionSummaryResponse(
                    s.Id,
                    s.CreatedAt,
                    s.ExpiresAt,
                    s.IpAddress,
                    s.UserAgent,
                    currentSessionId is { } current && s.Id == current,
                    s.ToDeviceMetadata()))
        ];
    }

    /// <inheritdoc />
    /// <remarks>
    /// The store aggregates the rotation chains (<see cref="IRefreshSessionStore.GetRecentSignInsAsync"/>),
    /// so the read is bounded by the 50-sign-in cap, never by how many times each sign-in rotated; the
    /// caller's own sign-in is found from the heads, or by one primary-key lookup (<see cref="SignInHistory"/>).
    /// </remarks>
    public Task<IReadOnlyList<SignInSummaryResponse>> ListSignInsAsync(
        UserIdentifierType userId,
        Guid? currentSessionId,
        CancellationToken cancellationToken) =>
        SignInHistory.ReadAsync(
            refreshSessions,
            userId,
            timeProvider.GetUtcNow().UtcDateTime,
            currentSessionId,
            cancellationToken,
            viewAsGrants);

    /// <inheritdoc />
    /// <remarks>
    /// The ownership check is the store query itself (<see cref="IRefreshSessionStore.FindByIdAsync"/>
    /// is scoped to the user), so another account's session id and an id that never existed produce
    /// the same <c>NotFound</c> and neither confirms the other user's session exists.
    /// <para>
    /// An already-revoked session writes nothing and answers <c>NotFound</c>
    /// (<c>Auth.SessionAlreadyRevoked</c>): the device list a user clicks through rendered it as live,
    /// so the client needs to know it was signed out earlier (a duplicate click, or a session the cap
    /// evicted between render and click) to say so instead of claiming this click signed it out. The
    /// session is the caller's own (the lookup above is user-scoped), so the answer reveals nothing
    /// about another account.
    /// </para>
    /// </remarks>
    public async Task<Result> RevokeSessionAsync(
        UserIdentifierType userId,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var session = await refreshSessions.FindByIdAsync(sessionId, userId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return Result.Failure(Error.NotFoundError(
                "Auth.SessionNotFound",
                "The session was not found.",
                nameof(IAuthenticationService.RevokeSessionByIdAsync),
                nameof(RefreshSession)));
        }

        if (session.IsRevoked)
        {
            return Result.Failure(Error.NotFoundError(
                "Auth.SessionAlreadyRevoked",
                "The session was already signed out.",
                nameof(IAuthenticationService.RevokeSessionByIdAsync),
                nameof(RefreshSession)));
        }

        session.Revoke(timeProvider.GetUtcNow().UtcDateTime, RefreshSession.ReasonSignedOut);
        await refreshSessions.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    /// <inheritdoc />
    /// <remarks>
    /// The lookup is user-scoped (<see cref="IRefreshSessionStore.FindByIdAsync"/>), so another
    /// account's session id is indistinguishable from a nonexistent one. A revoked or expired session
    /// answers the same not-found failure: a device list never shows it, and a client reporting on a
    /// dead session has nothing left to describe.
    /// </remarks>
    public async Task<Result> RecordDeviceAsync(
        UserIdentifierType userId,
        Guid sessionId,
        DeviceMetadata device,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);

        var session = await refreshSessions.FindByIdAsync(sessionId, userId, cancellationToken).ConfigureAwait(false);
        if (session is null || !session.IsActiveAt(timeProvider.GetUtcNow().UtcDateTime))
        {
            return Result.Failure(Error.NotFoundError(
                "Auth.SessionNotFound",
                "The session was not found.",
                nameof(RecordDeviceAsync),
                nameof(RefreshSession)));
        }

        var recorded = session.RecordDevice(device);
        if (recorded.IsFailure)
        {
            return recorded;
        }

        await refreshSessions.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    /// <summary>
    /// The refresh rejection, shared by every failing branch except a rotation race inside the reuse
    /// grace (answered with <see cref="RefreshSupersededError"/>), so a caller cannot tell an unknown
    /// token from an expired one from a replayed one (the reuse case still revokes the family
    /// internally).
    /// </summary>
    private static Error InvalidRefreshTokenError() =>
        Error.Unauthorized(
            "Auth.InvalidRefreshToken",
            "Invalid or expired refresh token.",
            nameof(IAuthenticationService.RefreshTokenAsync));

    /// <summary>
    /// The answer to a token that a sibling request rotated within
    /// <see cref="RefreshSessionSettings.ReuseGraceSeconds"/>: a transient <c>409 Conflict</c>, so the
    /// client keeps its session and retries with the winner's token instead of being signed out.
    /// </summary>
    private static Error RefreshSupersededError() =>
        Error.Conflict(
            "Auth.RefreshSuperseded",
            "The refresh token was already rotated by a concurrent request; retry with the current session.",
            nameof(IAuthenticationService.RefreshTokenAsync));

    /// <summary>
    /// Resolves the session behind a presented refresh token and decides whether it may be rotated.
    /// The three rejections are deliberately different in what they do behind an identical error:
    /// an unknown hash (or one belonging to another account) says nothing about a live session and is
    /// failed alone, since revoking the family on it would let anyone holding one of this user's
    /// expired access tokens sign them out everywhere by posting a random token; a <b>revoked</b> row
    /// splits by why it was revoked: one already rotated away has come back, which is the BR-206 reuse
    /// signal that revokes every live session the user holds (unless it was rotated within
    /// <see cref="RefreshSessionSettings.ReuseGraceSeconds"/>, a race answered 409 with nothing
    /// revoked), while one that was signed out, evicted by the session cap or already swept by an
    /// earlier reuse event only lost its session, so that request fails alone (a swept row is dead by
    /// construction, so re-revoking on it would only sign the user out of the sessions they
    /// re-established, on demand of anyone holding a swept token); an <b>expired</b> row is an
    /// ordinary end of life, so that device re-authenticates and the user's other devices keep
    /// working.
    /// </summary>
    private async Task<Result<RefreshSession>> ResolveRotatableSessionAsync(
        UserIdentifierType userId,
        string refreshToken,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return Result.Failure<RefreshSession>(InvalidRefreshTokenError());
        }

        var session = await refreshSessions
            .FindByTokenHashAsync(RefreshSession.HashToken(refreshToken), cancellationToken)
            .ConfigureAwait(false);

        if (session is null || !EqualityComparer<UserIdentifierType>.Default.Equals(session.UserId, userId))
        {
            return Result.Failure<RefreshSession>(InvalidRefreshTokenError());
        }

        if (session.IsRevoked)
        {
            if (!IsReuseSignal(session))
            {
                // Signed out (one device, everywhere, password change), evicted by the session cap or
                // already swept by an earlier reuse event: this device simply lost its session, which
                // is not a new theft signal, so only this request fails and the user's other live
                // sessions keep working.
                return Result.Failure<RefreshSession>(InvalidRefreshTokenError());
            }

            if (IsWithinRotationGrace(session, now))
            {
                // A sibling request (another tab, or this browser served by another replica) rotated
                // this token a moment ago: a race, not a replay, so nothing is revoked.
                return Result.Failure<RefreshSession>(RefreshSupersededError());
            }

            var (recovered, superseded) = await FindRecoverableSuccessorAsync(session, now, cancellationToken)
                .ConfigureAwait(false);
            if (recovered is not null)
            {
                // The client never received this rotation's response, so it still holds the old pair:
                // rotate the never-presented successor in its place (the caller's normal rotation claim)
                // instead of signing the user out everywhere.
                LogLostResponseRecovered(session.Id, recovered.Id, now - session.RevokedAt.GetValueOrDefault());
                return Result.Success(recovered);
            }

            if (superseded)
            {
                // A sibling request presenting this same stale token recovered it a moment ago: the
                // same rotation race the grace covers, one hop further down the chain.
                return Result.Failure<RefreshSession>(RefreshSupersededError());
            }

            await RevokeFamilyOnReuseAsync(userId, now, cancellationToken).ConfigureAwait(false);

            return Result.Failure<RefreshSession>(InvalidRefreshTokenError());
        }

        return session.ExpiresAt <= now
            ? Result.Failure<RefreshSession>(InvalidRefreshTokenError())
            : Result.Success(session);
    }

    /// <summary>
    /// Mints a refresh token, opens its session, and stages the insert (without saving). Evicts the
    /// user's oldest live session first when the cap is already full.
    /// </summary>
    /// <returns>The plaintext refresh token to hand to the client, and the new session's id.</returns>
    private async Task<Result<IssuedSession>> OpenSessionAsync(
        UserIdentifierType userId,
        DateTime now,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        var refreshToken = tokenService.GenerateRefreshToken();
        var sessionResult = RefreshSession.Create(
            userId,
            refreshToken,
            now,
            now.Add(RefreshTokenLifetime),
            ipAddress,
            userAgent);

        if (!sessionResult.TryGetValue(out var session))
        {
            return Result.Failure<IssuedSession>(sessionResult.Errors);
        }

        await EnforceSessionCapAsync(userId, now, cancellationToken).ConfigureAwait(false);
        await refreshSessions.AddAsync(session, cancellationToken).ConfigureAwait(false);

        return Result.Success(new IssuedSession(refreshToken, session.Id));
    }

    /// <summary>
    /// Revokes the presented session, links it to a freshly minted successor, and persists both
    /// (BR-205 rotation). Rotation replaces one session with one, so the cap is not re-evaluated here.
    /// <para>
    /// The revocation is a <see cref="IRefreshSessionStore.TryRotateAsync"/> claim rather than an
    /// in-memory mutation: two requests presenting the same still-live token both read an un-revoked
    /// row, and the store is what decides which of them owns the rotation. The loser re-reads the row
    /// untracked (<see cref="IRefreshSessionStore.FindByIdUntrackedAsync"/>): a rotation within
    /// <see cref="RefreshSessionSettings.ReuseGraceSeconds"/> is answered 409 with nothing revoked, a
    /// sign-out, cap eviction or earlier reuse sweep of the same row fails that request alone (as the
    /// lookup path does), and anything else is answered exactly like a replay (family revoked, BR-206).
    /// </para>
    /// </summary>
    /// <returns>The plaintext successor token to hand to the client, and the successor's session id.</returns>
    private async Task<Result<IssuedSession>> RotateSessionAsync(
        RefreshSession session,
        UserIdentifierType userId,
        DateTime now,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        // The successor continues the presented session's sign-in (SignInId), which is what lets the
        // sign-in history fold a rotation chain into one row.
        var refreshToken = tokenService.GenerateRefreshToken();
        var successorResult = session.CreateSuccessor(
            refreshToken,
            now,
            now.Add(RefreshTokenLifetime),
            ipAddress,
            userAgent);

        if (!successorResult.TryGetValue(out var successor))
        {
            return Result.Failure<IssuedSession>(successorResult.Errors);
        }

        var rotated = await refreshSessions
            .TryRotateAsync(session, successor, now, cancellationToken)
            .ConfigureAwait(false);

        if (!rotated)
        {
            // Another request claimed this exact token first, so this one is holding a token that has
            // already been spent. The tracked copy was read before that claim and still shows the row
            // live, so the row is re-read as the database holds it now: a rotation inside the grace
            // is a race and is answered 409 with nothing revoked.
            var current = await refreshSessions
                .FindByIdUntrackedAsync(session.Id, cancellationToken)
                .ConfigureAwait(false);
            if (current is not null && !IsReuseSignal(current))
            {
                // The race was lost to a sign-out, a cap eviction or a reuse sweep of this same row:
                // that device lost its session, which is not a new theft signal, so only this request
                // fails, exactly as the lookup path answers the same row (ResolveRotatableSessionAsync).
                return Result.Failure<IssuedSession>(InvalidRefreshTokenError());
            }

            if (current is not null && IsWithinRotationGrace(current, now))
            {
                return Result.Failure<IssuedSession>(RefreshSupersededError());
            }

            // Rotated longer ago than the grace, or unreadable: that is indistinguishable from a
            // replay, and it gets the replay answer: the whole live family
            // goes (BR-206).
            await RevokeFamilyOnReuseAsync(userId, now, cancellationToken).ConfigureAwait(false);

            return Result.Failure<IssuedSession>(InvalidRefreshTokenError());
        }

        return Result.Success(new IssuedSession(refreshToken, successor.Id));
    }

    /// <summary>
    /// Whether presenting this revoked session's token is token reuse (BR-206): it was already
    /// rotated (the rotated reason or a successor hash). A session that was signed out, evicted by
    /// the cap or already flagged as reuse is not: a flagged row was swept by an earlier reuse event
    /// and is dead by construction, so presenting it fails that request alone instead of revoking the
    /// user's newer sessions again (a genuine replay lands on a rotated row, which keeps the family
    /// revoke). Any other or missing reason is treated as reuse, which keeps the conservative answer
    /// for rows this code does not recognize.
    /// </summary>
    private static bool IsReuseSignal(RefreshSession session)
    {
        if (session.ReplacedByTokenHash is not null)
        {
            return true;
        }

        return session.ReasonRevoked is not (RefreshSession.ReasonSignedOut
            or RefreshSession.ReasonSessionCap
            or RefreshSession.ReasonReuseDetected);
    }

    /// <summary>
    /// Whether a revoked session was rotated less than
    /// <see cref="RefreshSessionSettings.ReuseGraceSeconds"/> ago, which makes a second presentation of
    /// its token a rotation race rather than token reuse. Only the <c>Rotated</c> reason qualifies; a
    /// row already flagged as reuse, signed out or evicted never reaches this check, because
    /// <see cref="IsReuseSignal"/> fails it alone first, however recent. A revocation
    /// stamped slightly ahead of this clock (another replica's) counts as inside the grace.
    /// </summary>
    private bool IsWithinRotationGrace(RefreshSession session, DateTime now)
    {
        var grace = TimeSpan.FromSeconds(refreshSessionSettings.Value.ReuseGraceSeconds);

        return grace > TimeSpan.Zero
            && string.Equals(session.ReasonRevoked, RefreshSession.ReasonRotated, StringComparison.Ordinal)
            && session.RevokedAt is { } revokedAt
            && now - revokedAt < grace;
    }

    /// <summary>
    /// The successor a lost-response recovery may rotate in place of <paramref name="presented"/>, or
    /// null when the presentation is reuse (BR-206). It qualifies only when recovery is configured
    /// (<see cref="RefreshSessionSettings.LostResponseRecoveryMinutes"/>), the presented row was
    /// revoked as <c>Rotated</c> inside that window, and its successor belongs to the same user and is
    /// still live: a successor that was ever presented would itself be revoked, and that is exactly the
    /// two-holders signal that must keep revoking the family. The one exception is a successor rotated
    /// within <see cref="RefreshSessionSettings.ReuseGraceSeconds"/>: a sibling request presenting the
    /// same stale token just recovered it, which is a rotation race, reported as superseded.
    /// </summary>
    private async Task<(RefreshSession? Recovered, bool Superseded)> FindRecoverableSuccessorAsync(
        RefreshSession presented,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var window = TimeSpan.FromMinutes(refreshSessionSettings.Value.LostResponseRecoveryMinutes);
        if (window <= TimeSpan.Zero
            || !string.Equals(presented.ReasonRevoked, RefreshSession.ReasonRotated, StringComparison.Ordinal)
            || presented.ReplacedByTokenHash is not { } successorHash
            || presented.RevokedAt is not { } revokedAt
            || now - revokedAt > window)
        {
            return (null, false);
        }

        var successor = await refreshSessions.FindByTokenHashAsync(successorHash, cancellationToken).ConfigureAwait(false);
        if (successor is null || !EqualityComparer<UserIdentifierType>.Default.Equals(successor.UserId, presented.UserId))
        {
            return (null, false);
        }

        return successor.IsActiveAt(now)
            ? (successor, false)
            : (null, IsWithinRotationGrace(successor, now));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Refresh recovered from a lost response: session {PresentedSessionId} was rotated {Elapsed} ago and its never-presented successor {SuccessorSessionId} is rotated in its place")]
    private static partial void LogLostResponseRecovered(ILogger logger, Guid presentedSessionId, Guid successorSessionId, TimeSpan elapsed);

    private void LogLostResponseRecovered(Guid presentedSessionId, Guid successorSessionId, TimeSpan elapsed) =>
        LogLostResponseRecovered(logger ?? NullLogger<AuthSessionIssuer>.Instance, presentedSessionId, successorSessionId, elapsed);

    // The user id and the count only: never the client IP or user agent, which are personal data
    // (RefreshSession [Pii]) and would put a device fingerprint into every log sink.
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Refresh token reuse detected for user {UserId}; {RevokedCount} live sessions revoked")]
    private static partial void LogRefreshTokenReuseDetected(ILogger logger, UserIdentifierType userId, int revokedCount);

    /// <summary>
    /// The BR-206 answer to a replayed refresh token: revokes every live session the user holds as
    /// <see cref="RefreshSession.ReasonReuseDetected"/>, saves, logs one Warning so an operator
    /// sees the event, and counts it once on <c>mmca.auth.refresh_reuse</c>. Both reuse paths (the
    /// lookup that lands on a rotated row, and the loser of a rotation claim) end here, so each event
    /// logs and counts exactly once.
    /// </summary>
    private async Task RevokeFamilyOnReuseAsync(UserIdentifierType userId, DateTime now, CancellationToken cancellationToken)
    {
        var revoked = await RevokeLiveSessionsAsync(userId, RefreshSession.ReasonReuseDetected, now, cancellationToken)
            .ConfigureAwait(false);
        await refreshSessions.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        LogRefreshTokenReuseDetected(logger ?? NullLogger<AuthSessionIssuer>.Instance, userId, revoked);
        AuthSecurityMetrics.RecordRefreshReuse();
    }

    /// <summary>Revokes every un-revoked session the user holds, without saving.</summary>
    /// <returns>How many sessions were revoked.</returns>
    private async Task<int> RevokeLiveSessionsAsync(
        UserIdentifierType userId,
        string reason,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var sessions = await refreshSessions.GetUnrevokedByUserAsync(userId, cancellationToken).ConfigureAwait(false);
        var revoked = 0;
        foreach (var session in sessions)
        {
            if (session.Revoke(now, reason).IsSuccess)
            {
                revoked++;
            }
        }

        return revoked;
    }

    /// <summary>
    /// Makes room for one more session: while the user is at or over the cap
    /// (<c>RefreshSessions:MaxActiveSessionsPerUser</c>, default 10, validated to the range 1-1000 at
    /// startup), revokes the oldest live one rather than refusing the sign-in. Expired-but-unrevoked
    /// rows do not count against the cap (they authenticate nobody); they age out with the
    /// framework's own retention sweep over the table (<c>RefreshSessionCleanupService</c>, window
    /// <c>RefreshSessions:RetentionDays</c>), which the host runs automatically once
    /// <c>RefreshSessions:Enabled</c> is set.
    /// </summary>
    private async Task EnforceSessionCapAsync(UserIdentifierType userId, DateTime now, CancellationToken cancellationToken)
    {
        var cap = refreshSessionSettings.Value.MaxActiveSessionsPerUser;
        var live = (await refreshSessions.GetUnrevokedByUserAsync(userId, cancellationToken).ConfigureAwait(false))
            .Where(s => s.IsActiveAt(now))
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Id)
            .ToList();

        for (var index = 0; index <= live.Count - cap; index++)
        {
            live[index].Revoke(now, RefreshSession.ReasonSessionCap);
        }
    }

    /// <summary>
    /// What opening or rotating a session produces: the plaintext token the client is handed (which
    /// exists nowhere else, since the store keeps only its hash) and the row's id, which is what the
    /// access token's <c>sid</c> claim carries.
    /// </summary>
    private sealed record IssuedSession(string RefreshToken, Guid SessionId);

    /// <summary>
    /// Pass-through <see cref="ITokenService"/> that appends the armed claims to every access token it
    /// mints, the configured-lifetime and the short-lived kind alike: the current session's <c>sid</c>
    /// while <see cref="CurrentSessionId"/> is set, the verified second factor's <c>mfa</c> while
    /// <see cref="CurrentMultiFactorMethod"/> is set, and the sign-in instant as <c>auth_time</c> while
    /// <see cref="CurrentAuthTime"/> is set. With none armed it is the plain inner service.
    /// </summary>
    /// <remarks>
    /// This is what keeps the claim additive. The alternative (an extra parameter on the app's
    /// <c>CreateAccessToken</c> hook) would be a compile break for every consumer, for a claim the
    /// app has no decision to make about.
    /// </remarks>
    private sealed class SessionStampingTokenService(ITokenService inner) : ITokenService
    {
        /// <summary>The session whose id is stamped on the next token, or null to mint unchanged.</summary>
        public Guid? CurrentSessionId { get; set; }

        /// <summary>
        /// The <c>mfa</c> claim value stamped on the next token, or null to mint no such claim. Set
        /// only when a second factor really verified for this request.
        /// </summary>
        public string? CurrentMultiFactorMethod { get; set; }

        /// <summary>The sign-in instant stamped on the next token as <c>auth_time</c>, or null to mint no such claim.</summary>
        public DateTimeOffset? CurrentAuthTime { get; set; }

        /// <inheritdoc />
        public TimeSpan AccessTokenLifetime => inner.AccessTokenLifetime;

        /// <inheritdoc />
        public TimeSpan RefreshTokenLifetime => inner.RefreshTokenLifetime;

        /// <inheritdoc />
        public string GenerateAccessToken(
            UserIdentifierType userId,
            string email,
            string role,
            string fullName,
            IEnumerable<Claim>? additionalClaims = null) =>
            inner.GenerateAccessToken(userId, email, role, fullName, Stamp(additionalClaims));

        /// <inheritdoc />
        public string GenerateShortLivedAccessToken(
            UserIdentifierType userId,
            string email,
            string role,
            string fullName,
            IEnumerable<Claim>? additionalClaims,
            TimeSpan lifetime) =>
            inner.GenerateShortLivedAccessToken(userId, email, role, fullName, Stamp(additionalClaims), lifetime);

        /// <inheritdoc />
        public string GenerateRefreshToken() => inner.GenerateRefreshToken();

        /// <inheritdoc />
        public ClaimsPrincipal? GetPrincipalFromExpiredToken(string token) =>
            inner.GetPrincipalFromExpiredToken(token);

        /// <summary>Appends the armed claims to the caller's, or hands the caller's back when none is armed.</summary>
        /// <param name="additionalClaims">The caller's extra claims.</param>
        /// <returns>The claims to mint with.</returns>
        private IEnumerable<Claim>? Stamp(IEnumerable<Claim>? additionalClaims)
        {
            if (CurrentSessionId is null && CurrentMultiFactorMethod is null && CurrentAuthTime is null)
            {
                return additionalClaims;
            }

            List<Claim> claims = additionalClaims is null ? [] : [.. additionalClaims];

            if (CurrentSessionId is { } sessionId)
            {
                // "D" (lower-case, hyphenated) is the canonical Guid text form, and the one
                // ClaimsPrincipalExtensions.FindSessionId parses back.
                claims.Add(new Claim(AuthClaimTypes.SessionId, sessionId.ToString("D", CultureInfo.InvariantCulture)));
            }

            if (CurrentMultiFactorMethod is { } method)
            {
                claims.Add(new Claim(AuthClaimTypes.MultiFactor, method));
            }

            if (CurrentAuthTime is { } authTime)
            {
                claims.Add(new Claim(
                    AuthClaimTypes.AuthTime,
                    authTime.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                    ClaimValueTypes.Integer64));
            }

            return claims;
        }
    }
}
