using System.Security.Claims;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Application.Auth.Administration;

/// <summary>
/// What an administrator may do to another account (ADR-116), whatever the caller came through:
/// never act on their own account, never grant or administer more than they hold, and give a role that
/// needs a second factor only to an enrolled account.
/// <see cref="UserAdministrationServiceBase{TUser, TUserDto}"/> applies all three; an app that
/// implements <see cref="IUserAdministrationService{TUserDto}"/> by hand must call them itself.
/// </summary>
/// <param name="permissions">The host's permission registry; without one there is no privilege ceiling.</param>
/// <param name="twoFactorStore">The host's two-factor store; without one no enrollment is asked for.</param>
/// <param name="multiFactor">The roles that need a second factor; none by default.</param>
public sealed class UserAdministrationRules(
    IPermissionRegistry? permissions = null,
    ITwoFactorStore? twoFactorStore = null,
    IOptions<MultiFactorAuthorizationSettings>? multiFactor = null)
{
    /// <summary>
    /// Refuses the actor's own account: an administrator who locks or re-roles it can no longer sign in,
    /// or no longer holds the permission, to undo it.
    /// </summary>
    /// <param name="actor">Who is acting.</param>
    /// <param name="userId">The account acted on.</param>
    /// <returns>A success result, or the <c>UserAdministration.Self</c> refusal.</returns>
    public static Result CheckNotOwnAccount(ClaimsPrincipal actor, UserIdentifierType userId) =>
        actor.GetUserId() is { } actorId && EqualityComparer<UserIdentifierType>.Default.Equals(actorId, userId)
            ? Result.Failure(Error.Forbidden(
                "UserAdministration.Self",
                "You cannot lock, unlock, change the roles of, or remove the second factor of your own account.",
                "userId"))
            : Result.Success();

    /// <summary>
    /// The privilege ceiling: refuses a role that grants a permission the actor does not hold, each
    /// evaluated as the permission authorization handler evaluates it. The refusal names no permission.
    /// </summary>
    /// <param name="actor">Who is acting.</param>
    /// <param name="role">The requested role, or the role the target account holds now.</param>
    /// <returns>A success result, or the <c>UserAdministration.PrivilegeCeiling</c> refusal.</returns>
    public Result CheckPrivilegeCeiling(ClaimsPrincipal actor, string role) =>
        permissions is null || permissions.GetPermissions(role).All(permission => actor.HoldsPermission(permissions, permission))
            ? Result.Success()
            : Result.Failure(Error.Forbidden(
                "UserAdministration.PrivilegeCeiling",
                "You cannot assign this role, or administer this account, because it carries permissions you do not hold.",
                "userId"));

    /// <summary>
    /// Refuses a role listed under <see cref="MultiFactorAuthorizationSettings.RequiredForRoles"/> for an
    /// account whose second factor is not on. A role that is not listed passes without a read.
    /// </summary>
    /// <param name="userId">The account the role is for.</param>
    /// <param name="role">The requested role.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the <c>UserAdministration.SecondFactorNotEnrolled</c> refusal.</returns>
    public async Task<Result> CheckSecondFactorAsync(
        UserIdentifierType userId,
        string role,
        CancellationToken cancellationToken = default)
    {
        if (twoFactorStore is null || !NeedsSecondFactor(role))
        {
            return Result.Success();
        }

        var state = await twoFactorStore.GetAsync(userId, cancellationToken).ConfigureAwait(false);

        return state?.IsTwoFactorEnabled == true
            ? Result.Success()
            : Result.Failure(Error.Conflict(
                "UserAdministration.SecondFactorNotEnrolled",
                "The account must turn on two-factor authentication before it can be given this role.",
                "roles"));
    }

    private bool NeedsSecondFactor(string role) =>
        multiFactor?.Value.RequiredForRoles.Any(entry =>
            !string.IsNullOrWhiteSpace(entry) && string.Equals(entry, role, StringComparison.OrdinalIgnoreCase)) == true;
}
