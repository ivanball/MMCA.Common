using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Authorization;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.API.Controllers.Administration;

/// <summary>
/// Base controller for the opt-in user-administration endpoints: read one account, list its live
/// sessions and its sign-in history, start a view-as session, lock and unlock, replace its roles, and remove a lost second factor. The roster itself is the app's generic paged
/// entity endpoint, not an action here.
/// </summary>
/// <remarks>
/// <para>
/// A derived controller supplies the route, the API version and the app's DTO, and nothing else:
/// </para>
/// <code>
/// [ApiController]
/// [Route("Admin/Users")]
/// [ApiVersion("1.0")]
/// public sealed class AdminUsersController(IUserAdministrationService&lt;UserDTO&gt; service)
///     : UsersAdminControllerBase&lt;UserDTO&gt;(service);
/// </code>
/// <para>
/// The route lives on the subclass (the <c>AuthControllerBase</c> precedent) because the app owns its
/// URL space; the action templates below are fixed, so a subclass routed at <c>Admin/Users</c> serves
/// <c>/Admin/Users/{userId}</c> and the rest.
/// </para>
/// <para>
/// <b>Gated on a capability, not a role name.</b> Every action requires
/// <see cref="AdministrationPermissions.ManageUsers"/>, resolved through the host's
/// <c>IPermissionRegistry</c>, so an app decides which of its roles is an administrator without this
/// file knowing any of them. A host that mounts the controller and grants the permission to nobody
/// serves endpoints that deny everyone, which is the safe direction.
/// </para>
/// <para>
/// <b>The service decides what the caller may do to the account</b>
/// (<see cref="UserAdministrationRules"/>); the lock, unlock and role actions hand it the caller and map
/// its refusals: 403 <c>UserAdministration.Self</c> for the caller's own account, 403
/// <c>UserAdministration.PrivilegeCeiling</c> when the requested role, or the account's current one,
/// grants a permission the caller does not hold, and 409
/// <c>UserAdministration.SecondFactorNotEnrolled</c> when a role listed under
/// <c>Authorization:MultiFactor:RequiredForRoles</c> is requested for an account with no second factor.
/// </para>
/// </remarks>
/// <typeparam name="TUserDto">The app's administration-facing user DTO.</typeparam>
/// <param name="administration">The app's user-administration service.</param>
[HasPermission(AdministrationPermissions.ManageUsers)]
public abstract partial class UsersAdminControllerBase<TUserDto>(
    IUserAdministrationService<TUserDto> administration) : ApiControllerBase
{
    /// <summary>The app's user-administration service (exposed for app-level overrides).</summary>
    protected IUserAdministrationService<TUserDto> Administration { get; } = administration;

    /// <summary>
    /// Returns one account.
    /// </summary>
    /// <param name="userId">The account to read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The account, or a Problem Details failure.</returns>
    [HttpGet("{userId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<TUserDto>> GetAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var result = await Administration.GetAsync(userId, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? HandleFailure(result.Errors) : Ok(result.Value);
    }

    /// <summary>
    /// Returns the account's live (signed-in) sessions, newest first. View only.
    /// </summary>
    /// <param name="userId">The account whose sessions to read.</param>
    /// <param name="sessions">The framework's session administration service, resolved per action.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The live sessions, or a Problem Details failure.</returns>
    [HttpGet("{userId}/sessions")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<IReadOnlyList<RefreshSessionSummaryResponse>>> GetSessionsAsync(
        UserIdentifierType userId,
        [FromServices] IUserSessionsAdministrationService sessions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessions);

        var result = await sessions.GetSessionsAsync(userId, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? HandleFailure(result.Errors) : Ok(result.Value);
    }

    /// <summary>
    /// Returns the account's sign-in history: one row per sign-in, ended ones included with how they
    /// ended, newest first, capped at the newest 50. View only.
    /// </summary>
    /// <param name="userId">The account whose sign-ins to read.</param>
    /// <param name="sessions">The framework's session administration service, resolved per action.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sign-ins, or a Problem Details failure.</returns>
    [HttpGet("{userId}/sign-ins")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<IReadOnlyList<SignInSummaryResponse>>> GetSignInsAsync(
        UserIdentifierType userId,
        [FromServices] IUserSessionsAdministrationService sessions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessions);

        var result = await sessions.GetSignInsAsync(userId, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? HandleFailure(result.Errors) : Ok(result.Value);
    }

    /// <summary>
    /// Starts a read-only view of the app as this account, of at most 15 minutes (ADR-137), and returns its token.
    /// Requires <see cref="AdministrationPermissions.ViewAsUsers"/> on top of the class's
    /// <see cref="AdministrationPermissions.ManageUsers"/>, and a reason. Refused for the caller's own
    /// account, an account that does not exist, a deleted account, a machine client's service
    /// account, a locked account, and an account that itself holds <c>users:view-as</c>.
    /// </summary>
    /// <remarks>
    /// 404 while <c>ViewAs:Enabled</c> is false, so a host that has not opted in serves nothing here,
    /// and on a service that does not hold the grant store (<c>ViewAs:HostsGrantStore</c> false).
    /// On a web host with the same-origin API proxy the proxy moves the token into its overlay cookie;
    /// the admin's own session is untouched.
    /// </remarks>
    /// <param name="userId">The account to view.</param>
    /// <param name="request">The reason for the access.</param>
    /// <param name="settings">The view-as settings, resolved per action.</param>
    /// <param name="viewAs">The view-as service, resolved per action.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The view-as token, or a Problem Details failure.</returns>
    [HttpPost("{userId}/view-as")]
    [HasPermission(AdministrationPermissions.ViewAsUsers)]
    [NonIdempotent("Each call issues a new grant row, which is the audit record of the access. A replayed response would hand back a token for a grant the caller may already have ended.")]
    [ProducesResponseType(typeof(ViewAsGrantResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<ViewAsGrantResponse>> StartViewAsAsync(
        UserIdentifierType userId,
        [FromBody] StartViewAsRequest request,
        [FromServices] IOptions<ViewAsSettings> settings,
        [FromServices] IViewAsService viewAs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(viewAs);

        if (!settings.Value.Enabled || !settings.Value.HostsGrantStore)
        {
            return NotFound();
        }

        if (User.GetUserId() is not { } staffUserId)
        {
            return Unauthorized();
        }

        var result = await viewAs
            .StartAsync(staffUserId, userId, request?.Reason, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsFailure)
        {
            return HandleFailure(result.Errors);
        }

        AdminActionMetrics.Record(AdminActionMetrics.ViewAsStart);
        return Ok(result.Value);
    }

    /// <summary>
    /// Locks an account, so it can no longer sign in. Refused with 403 for the caller's own account.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A service derived from <see cref="UserAdministrationServiceBase{TUser, TUserDto}"/> makes the lock
    /// take effect at once: it writes the soft-deleted user marker, so every host refuses the access
    /// tokens the account already holds, and revokes its live refresh sessions, so no new one is minted.
    /// A service that only revokes the sessions leaves each issued access token working until it expires.
    /// </para>
    /// <para>
    /// An administrator who locks their own account revokes their own sessions and can no longer sign
    /// in to undo it, so the self case is refused before anything is loaded, with the
    /// <c>UserAdministration.Self</c> error code.
    /// </para>
    /// <para>
    /// When the marker does not reach the shared store, the lock is still saved and the sessions still
    /// revoked, but the answer is 503 (<c>UserAdministration.LockMarkerNotWritten</c>), because the
    /// access tokens already issued keep working until they expire.
    /// </para>
    /// </remarks>
    /// <param name="userId">The account to lock.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>No content, or a Problem Details failure.</returns>
    [HttpPost("{userId}/lock")]
    [NonIdempotent("Locking is a state setter, not a create: a second lock re-evaluates the account's current state, and a cached 204 would answer a later unlock-then-lock cycle with a state the account is not in.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult> LockAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var result = await Administration.SetLockedAsync(User, userId, locked: true, cancellationToken).ConfigureAwait(false);

        return Completed(result, "lock", AdminActionMetrics.Lock, userId);
    }

    /// <summary>
    /// Unlocks an account. Refused with 403 for the caller's own account, as <see cref="LockAsync"/> is.
    /// </summary>
    /// <param name="userId">The account to unlock.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>No content, or a Problem Details failure.</returns>
    [HttpPost("{userId}/unlock")]
    [NonIdempotent("Unlocking is a state setter, not a create: a second unlock re-evaluates the account's current state, and a cached 204 would answer a later lock-then-unlock cycle with a state the account is not in.")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult> UnlockAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var result = await Administration.SetLockedAsync(User, userId, locked: false, cancellationToken).ConfigureAwait(false);

        return Completed(result, "unlock", AdminActionMetrics.Unlock, userId);
    }

    /// <summary>
    /// Replaces the set of roles an account holds. Refused with 403 for the caller's own account, so an
    /// administrator cannot drop the permissions that let them manage users and roles.
    /// </summary>
    /// <param name="userId">The account to re-role.</param>
    /// <param name="request">The complete set of roles the account should hold afterwards.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>No content, or a Problem Details failure.</returns>
    [HttpPut("{userId}/roles")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status409Conflict, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult> SetRolesAsync(
        UserIdentifierType userId,
        [FromBody] SetUserRolesRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await Administration
            .SetRolesAsync(User, userId, request.Roles, cancellationToken)
            .ConfigureAwait(false);

        return Completed(result, "set-roles", AdminActionMetrics.RoleChange, userId);
    }

    /// <summary>
    /// Removes the second factor of an account whose holder lost both their authenticator and their recovery
    /// codes, signs the account out everywhere and tells the person by email. Refused with 403 for the
    /// caller's own account.
    /// </summary>
    /// <remarks>
    /// 404 until the app registers an <see cref="ITwoFactorRemovalService"/>, so a host that has not opted in
    /// serves nothing here. The request must say how the person's identity was checked; that text goes on the
    /// account's audit trail together with who removed the factor, and the removal is refused when the host
    /// keeps no trail.
    /// </remarks>
    /// <param name="userId">The account.</param>
    /// <param name="request">How the person's identity was checked.</param>
    /// <param name="removal">The app's removal service, resolved per action; none when the app has not opted in.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the person was told, or a Problem Details failure.</returns>
    [HttpPost("{userId}/two-factor/remove")]
    [NonIdempotent("A second removal finds no second factor and answers 409. A replayed response would report a removal that a person who enrolled again meanwhile has undone.")]
    [ProducesResponseType(typeof(TwoFactorRemovalResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status409Conflict, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<TwoFactorRemovalResponse>> RemoveTwoFactorAsync(
        UserIdentifierType userId,
        [FromBody] RemoveTwoFactorRequest request,
        [FromServices] ITwoFactorRemovalService? removal = null,
        CancellationToken cancellationToken = default)
    {
        if (removal is null)
        {
            return NotFound();
        }

        var result = await removal.RemoveAsync(User, userId, request?.IdentityCheck, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return HandleFailure(result.Errors);
        }

        RecordCompleted("remove-two-factor", AdminActionMetrics.TwoFactorRemove, userId);
        return Ok(result.Value);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Administrator {ActorUserId} applied {Action} to user {UserId}")]
    private static partial void LogAdministered(ILogger logger, string action, UserIdentifierType userId, UserIdentifierType? actorUserId);

    /// <summary>
    /// Maps the service result to the response and, on success, records the action
    /// (<see cref="RecordCompleted"/>).
    /// </summary>
    /// <param name="result">The service result.</param>
    /// <param name="action">The action applied.</param>
    /// <param name="metricAction">The <c>action</c> tag the counter records (an <see cref="AdminActionMetrics"/> constant).</param>
    /// <param name="userId">The account the request targeted.</param>
    /// <returns>No content, or a Problem Details failure.</returns>
    private ActionResult Completed(Result result, string action, string metricAction, UserIdentifierType userId)
    {
        if (result.IsFailure)
        {
            return HandleFailure(result.Errors);
        }

        RecordCompleted(action, metricAction, userId);
        return NoContent();
    }

    /// <summary>
    /// Logs one line naming the action, the target account and the acting administrator, and counts the action
    /// once on <c>mmca.auth.admin_action</c>.
    /// </summary>
    private void RecordCompleted(string action, string metricAction, UserIdentifierType userId)
    {
        AdminActionMetrics.Record(metricAction);

        if (HttpContext?.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger(GetType()) is { } logger)
        {
            var actorUserId = User.GetUserId();
            LogAdministered(logger, action, userId, actorUserId);
        }
    }
}
