using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Idempotency;
using MMCA.Common.API.Middleware;
using MMCA.Common.API.Startup;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.API.Controllers;

/// <summary>
/// Base controller for authentication endpoints (login, register, refresh, session end, revoke,
/// signed-in devices, sign-in history, view-as end).
/// Downstream modules inherit and apply route/version attributes. Override <see cref="RegisterAsync"/>
/// to inject additional context beyond the client IP and user-agent it already passes. Password
/// change lives on <see cref="UserAccountAuthControllerBase{TChangePasswordCommand, TChangePreferencesCommand}"/>,
/// which derives from this base and dispatches the app's change-password command.
/// <para>
/// <b>Anti-spray throttling is on by default.</b> <see cref="LoginAsync"/> and
/// <see cref="RegisterAsync"/> carry
/// <see cref="WebApplicationBuilderExtensions.RateLimitPolicyAuthIp"/>, so any consumer inheriting
/// this base gets per-IP protection without opting in. Left for each app to attach, an app that
/// simply inherited these actions would silently have no spray protection at all. The
/// global limiter deliberately no-ops for anonymous traffic and account lockout is per-email, so a
/// spray (one password, many emails) from one source is otherwise unthrottled.
/// </para>
/// <para>
/// <b><see cref="RefreshAsync"/> is deliberately NOT throttled.</b> Refresh is automatic and
/// periodic rather than user-initiated, and Blazor Server circuits issue it server-side, so every
/// Server-circuit user shares the UI host's IP. A per-IP window there would throttle ordinary token
/// renewal for everyone behind that host. Refresh tokens are also high-entropy, so brute force is
/// not the threat password spraying is.
/// </para>
/// <para>
/// Consumers must call <c>AddCommonRateLimiting()</c> (which registers the policy). A consumer that
/// inherits this base without it fails loudly on the unregistered policy (at startup when no rate
/// limiter is registered at all, otherwise on the first request to the action) rather than
/// silently.
/// </para>
/// </summary>
public abstract class AuthControllerBase(
    IAuthenticationService authenticationService,
    ICurrentUserService currentUserService) : ApiControllerBase
{
    /// <summary>The authentication service for this controller.</summary>
    protected IAuthenticationService AuthenticationService { get; } = authenticationService;

    /// <summary>The current user service for this controller.</summary>
    protected ICurrentUserService CurrentUserService { get; } = currentUserService;

    /// <summary>
    /// The caller's IP, recorded on the refresh session and used for the BR-213 registration rate
    /// limit. Reads the connection's remote address, which behind a proxy is the forwarded value
    /// only when the host has configured <c>UseForwardedHeaders</c>.
    /// </summary>
    protected string? ClientIpAddress => HttpContext?.Connection.RemoteIpAddress?.ToString();

    /// <summary>
    /// The caller's user-agent, recorded on the refresh session so a device list can name the
    /// session a user is looking at. Purely informational: nothing validates against it.
    /// </summary>
    protected string? ClientUserAgent => HttpContext?.Request.Headers.UserAgent.ToString();

    /// <summary>
    /// Authenticates a user with email and password, returning access and refresh tokens.
    /// </summary>
    [HttpPost("login")]
    [NonIdempotent("Login issues a token pair. A replayed response would hand a retrying client the tokens minted for an earlier call, extending the lifetime of credentials the caller may already have discarded.")]
    [AllowAnonymous]
    [EnableRateLimiting(WebApplicationBuilderExtensions.RateLimitPolicyAuthIp)]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<AuthenticationResponse>> LoginAsync(
        [FromBody] LoginRequest request,
        CancellationToken cancellationToken)
    {
        var result = await AuthenticationService
            .LoginAsync(request, ClientIpAddress, ClientUserAgent, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : Ok(result.Value);
    }

    /// <summary>
    /// Registers a new user account and returns authentication tokens.
    /// The caller's IP and user-agent are passed to the service; override in derived controllers to
    /// pass further context.
    /// </summary>
    [HttpPost("register")]
    [NonIdempotent("Register issues a token pair. A replayed response would hand a retrying client tokens minted for an earlier call, and would keep serving them after the session was revoked; a retry hits the email-exists 409 instead, which is the correct answer.")]
    [AllowAnonymous]
    [EnableRateLimiting(WebApplicationBuilderExtensions.RateLimitPolicyAuthIp)]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(RegistrationPendingResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status409Conflict, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<AuthenticationResponse>> RegisterAsync(
        [FromBody] RegisterRequest request,
        CancellationToken cancellationToken)
    {
        var result = await AuthenticationService
            .RegisterAsync(request, ClientIpAddress, ClientUserAgent, cancellationToken)
            .ConfigureAwait(false);

        return RegistrationResult(result, request.Email);
    }

    /// <summary>
    /// Maps a registration result to its response: <c>201 Created</c> with the token pair when a
    /// session was opened, <c>202 Accepted</c> with a <see cref="RegistrationPendingResponse"/> (and
    /// <c>Cache-Control: no-store</c>) when the account was created but the host requires a confirmed
    /// address first (<see cref="RegistrationOutcome.IsConfirmationPending"/>), and the Problem Details
    /// failure otherwise. A derived controller that overrides <see cref="RegisterAsync"/> returns this
    /// instead of writing the <c>201</c> itself, so the pending case never answers a token-less
    /// <c>201</c>.
    /// </summary>
    /// <param name="result">The result of <see cref="IAuthenticationService.RegisterAsync"/>.</param>
    /// <param name="email">The address from the registration request.</param>
    /// <returns>The action result for the register endpoint.</returns>
    protected ActionResult<AuthenticationResponse> RegistrationResult(Result<AuthenticationResponse> result, string email)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(email);

        if (result.IsFailure)
        {
            return HandleFailure(result.Errors);
        }

        if (result.Value.IsConfirmationPending())
        {
            if (HttpContext is { } httpContext)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
            }

            return StatusCode(StatusCodes.Status202Accepted, new RegistrationPendingResponse(email.Trim()));
        }

        return StatusCode(StatusCodes.Status201Created, result.Value);
    }

    /// <summary>
    /// Exchanges an expired access token and valid refresh token for a new token pair.
    /// <para>
    /// A refresh token that a concurrent request rotated less than
    /// <c>RefreshSessions:ReuseGraceSeconds</c> ago is answered <c>409 Conflict</c>
    /// (<c>Auth.RefreshSuperseded</c>) with nothing revoked: the session is still live, and the client
    /// should retry with the winner's token rather than sign out.
    /// </para>
    /// </summary>
    [HttpPost("refresh")]
    [NonIdempotent("Refresh rotates the refresh token and issues a new pair. Replaying a stored response would return a token the rotation has already invalidated, so the client would be handed dead credentials instead of live ones.")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status409Conflict, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<AuthenticationResponse>> RefreshAsync(
        [FromBody] RefreshTokenRequest request,
        CancellationToken cancellationToken)
    {
        var result = await AuthenticationService
            .RefreshTokenAsync(request, ClientIpAddress, ClientUserAgent, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : Ok(result.Value);
    }

    /// <summary>
    /// Ends the one session behind a refresh token, with the token as the only proof. The Blazor web
    /// head calls it server-to-server when the browser deletes its session cookies at sign-out
    /// (<c>DELETE /auth/session-cookie</c>), because that host holds the HttpOnly refresh cookie but
    /// not the session store, and a Server circuit signing out during a view-as session never holds
    /// the staff user's own access token.
    /// </summary>
    /// <remarks>
    /// Anonymous, and always <c>204 No Content</c>: a live matching session is revoked, and an empty,
    /// unknown, expired or already-revoked token changes nothing (see
    /// <see cref="IAuthSessionIssuer.SignOutByRefreshTokenAsync"/>), so the answer reveals nothing about
    /// the token. Not throttled, for the reason <see cref="RefreshAsync"/> is not: every Server-circuit
    /// sign-out reaches it from the UI host's one address, and a refresh token is high-entropy.
    /// </remarks>
    /// <param name="request">The refresh token to end.</param>
    /// <param name="sessionIssuer">The session store's issuer, resolved per action.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>No content.</returns>
    [HttpPost("session/end")]
    [NonIdempotent("Revocation must reach the store on every call. Replaying a cached 204 would report a session as ended when the store was never touched.")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public virtual async Task<ActionResult> EndSessionAsync(
        [FromBody] EndSessionRequest request,
        [FromServices] IAuthSessionIssuer sessionIssuer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sessionIssuer);

        await sessionIssuer.SignOutByRefreshTokenAsync(request.RefreshToken, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Signs the current user out everywhere: revokes every one of their refresh sessions. This is the
    /// explicit "sign out of all devices" action; the everyday sign-out is
    /// <see cref="RevokeCurrentSessionAsync"/>, which ends only the calling device, and
    /// <see cref="RevokeSessionAsync"/> ends one named device from the device list.
    /// </summary>
    [HttpPost("revoke")]
    [NonIdempotent("Revocation must reach the store on every call. Replaying a cached 204 would report success for a revoke that never ran, leaving a refresh token live after the user asked for it to be killed.")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public virtual async Task<ActionResult> RevokeAsync(CancellationToken cancellationToken)
    {
        var userId = CurrentUserService.UserId;
        if (userId is null)
            return Unauthorized();

        var result = await AuthenticationService
            .RevokeAllSessionsAsync(userId.Value, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : NoContent();
    }

    /// <summary>
    /// Signs out the calling device only: ends the sign-in of the refresh session named by the access
    /// token's own <c>sid</c> claim, rotated away since or not, and leaves the account's other devices
    /// signed in. A token without <c>sid</c> revokes every session, as <see cref="RevokeAsync"/> does.
    /// </summary>
    /// <remarks>
    /// A sign-in that already ended, or no longer exists, answers 204 like a fresh revoke: the
    /// device is signed out either way, and a sign-out is never a failure to show the user.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("revoke/current")]
    [NonIdempotent("Revocation must reach the store on every call. Replaying a cached 204 would report success for a revoke that never ran, leaving this device's refresh token live after the user signed out.")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public virtual async Task<ActionResult> RevokeCurrentSessionAsync(CancellationToken cancellationToken)
    {
        var userId = CurrentUserService.UserId;
        if (userId is null)
            return Unauthorized();

        var result = User.FindSessionId() is { } sessionId
            ? await AuthenticationService.RevokeSessionByIdAsync(userId.Value, sessionId, cancellationToken).ConfigureAwait(false)
            : await AuthenticationService.RevokeAllSessionsAsync(userId.Value, cancellationToken).ConfigureAwait(false);

        return result.IsFailure && result.Errors.Any(e => e.Type != ErrorType.NotFound)
            ? HandleFailure(result.Errors)
            : NoContent();
    }

    /// <summary>
    /// Lists the caller's signed-in devices: one row per live refresh session, newest first, with the
    /// device the calling token was minted for flagged <c>IsCurrent</c>.
    /// </summary>
    /// <remarks>
    /// The current-device flag comes from the access token's own <c>sid</c> claim, so no client state
    /// is involved and nothing has to send a refresh token to a read endpoint. A token issued before
    /// <c>sid</c> shipped simply flags no row.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The caller's live sessions.</returns>
    [HttpGet("my-sessions")]
    [Authorize]
    [ProducesResponseType(typeof(IReadOnlyList<RefreshSessionSummaryResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public virtual async Task<ActionResult<IReadOnlyList<RefreshSessionSummaryResponse>>> GetMySessionsAsync(
        CancellationToken cancellationToken)
    {
        var userId = CurrentUserService.UserId;
        if (userId is null)
            return Unauthorized();

        var result = await AuthenticationService
            .GetSessionsAsync(userId.Value, User.FindSessionId(), cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : Ok(result.Value);
    }

    /// <summary>
    /// Records the device metadata a native client reports for the calling device: the refresh session
    /// named by the access token's own <c>sid</c> claim. A native app sends it once after each sign-in;
    /// rotation carries it to every successor session, so a refresh never has to send it again. The
    /// signed-in devices list and the sign-in history then name the device instead of describing its
    /// user-agent.
    /// </summary>
    /// <remarks>
    /// A PUT, so a retried call simply records the same values again. 404 when the token carries no
    /// <c>sid</c> (minted before <c>sid</c> shipped, so no session can be named) or names a session
    /// that is not this user's live session (revoked, expired, or gone).
    /// </remarks>
    /// <param name="device">The reported metadata.</param>
    /// <param name="sessionIssuer">The session issuer, resolved per action.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>No content, or a Problem Details failure.</returns>
    [HttpPut("sessions/current/device")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult> RecordCurrentSessionDeviceAsync(
        [FromBody] DeviceMetadata device,
        [FromServices] IAuthSessionIssuer sessionIssuer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(sessionIssuer);

        var userId = CurrentUserService.UserId;
        if (userId is null)
            return Unauthorized();

        if (User.FindSessionId() is not { } sessionId)
        {
            return HandleFailure([Error.NotFoundError(
                "Auth.SessionNotFound",
                "The session was not found.",
                nameof(RecordCurrentSessionDeviceAsync),
                nameof(MMCA.Common.Domain.Auth.RefreshSession))]);
        }

        var result = await sessionIssuer
            .RecordDeviceAsync(userId.Value, sessionId, device, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : NoContent();
    }

    /// <summary>
    /// Lists the caller's sign-in history: one row per sign-in (however often its refresh token
    /// rotated), ended sign-ins included with how they ended, newest first, capped at the newest 50,
    /// with the caller's own sign-in flagged <c>IsCurrent</c>.
    /// </summary>
    /// <remarks>
    /// The action takes no user id: the history read is always the authenticated caller's own, so
    /// another account's sign-ins cannot be requested here. An administrator reads another account's
    /// history through the user-administration endpoints, which require <c>users:manage</c>.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The caller's sign-ins.</returns>
    [HttpGet("my-sign-ins")]
    [Authorize]
    [ProducesResponseType(typeof(IReadOnlyList<SignInSummaryResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public virtual async Task<ActionResult<IReadOnlyList<SignInSummaryResponse>>> GetMySignInsAsync(
        CancellationToken cancellationToken)
    {
        var userId = CurrentUserService.UserId;
        if (userId is null)
            return Unauthorized();

        var result = await AuthenticationService
            .GetSignInsAsync(userId.Value, User.FindSessionId(), cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : Ok(result.Value);
    }

    /// <summary>
    /// Ends the caller's read-only view-as session (ADR-137): its grant is marked ended, so the same
    /// token is refused on the next request instead of at its expiry. The one non-safe call a view-as
    /// token may make.
    /// </summary>
    /// <remarks>
    /// 404 while <c>ViewAs:Enabled</c> is false or this host does not hold the grant store
    /// (<c>ViewAs:HostsGrantStore</c>), and 400 (<c>ViewAs.NotViewing</c>) for a caller whose token is
    /// not a view-as token. On success it also writes the grant-ended marker to the shared cache, so
    /// the other services of a multi-service host refuse the token on their next request too. On a web
    /// host with the same-origin API proxy the proxy also deletes its overlay cookie, which returns the
    /// browser to the staff user's own session.
    /// </remarks>
    /// <param name="settings">The view-as settings, resolved per action.</param>
    /// <param name="viewAs">The view-as service, resolved per action.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>No content, or a Problem Details failure.</returns>
    [HttpPost("view-as/end")]
    [ViewAsEndEndpoint]
    [NonIdempotent("Ending a grant must reach the store on every call. Replaying a cached 204 would report a view as ended when the grant was never touched.")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult> EndViewAsAsync(
        [FromServices] IOptions<ViewAsSettings> settings,
        [FromServices] IViewAsService viewAs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(viewAs);

        if (!settings.Value.Enabled || !settings.Value.HostsGrantStore)
        {
            return NotFound();
        }

        if (!Guid.TryParse(User.FindFirst(AuthClaimTypes.ViewAsGrant)?.Value, out var grantId)
            || !UserIdentifierType.TryParse(User.FindFirst(AuthClaimTypes.ViewAsActor)?.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var staffUserId))
        {
            return HandleFailure([Error.Validation("ViewAs.NotViewing", "The caller is not viewing as another user.")]);
        }

        var result = await viewAs.EndAsync(grantId, staffUserId, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return HandleFailure(result.Errors);
        }

        // The services of a multi-service host that do not hold the grant store read this marker
        // from the shared cache instead of the grant row.
        await ViewAsEndedMarker.WriteAsync(HttpContext?.RequestServices, User, grantId, cancellationToken).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Signs one device out: ends the sign-in the caller's session with this identifier belongs to.
    /// </summary>
    /// <remarks>
    /// The session is named in the route rather than by its refresh token, so a client can sign out a
    /// device it does not hold the token for (which is the whole point of a device list). Ownership is
    /// enforced in the store query, so another account's session id answers 404 exactly as a
    /// nonexistent one does. A session since rotated away still signs its device out. A sign-in that
    /// already ended also answers 404 (code <c>Auth.SessionAlreadyRevoked</c>) and writes nothing, so
    /// the device list can say so rather than claim this click signed the device out.
    /// </remarks>
    /// <param name="sessionId">The session to revoke.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("revoke/{sessionId:guid}")]
    [NonIdempotent("Revocation must reach the store on every call. Replaying a cached 204 would report success for a revoke that never ran, leaving a device signed in after the user asked for it to be signed out.")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult> RevokeSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var userId = CurrentUserService.UserId;
        if (userId is null)
            return Unauthorized();

        var result = await AuthenticationService
            .RevokeSessionByIdAsync(userId.Value, sessionId, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : NoContent();
    }
}
