using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth.Administration;

/// <summary>
/// The surface <c>RolesAdminControllerBase</c> talks to: list the host's roles with their permissions,
/// and replace the STORED permissions of one role.
/// </summary>
/// <remarks>
/// <para>
/// Unlike <see cref="IUserAdministrationService{TUserDto}"/>, this one has a shipped implementation:
/// everything it needs is already framework-owned (the compiled <c>IPermissionRegistry</c> and the
/// stored <c>IPermissionGrantStore</c>), so <c>AddStoredPermissionGrants(configuration)</c> registers a default
/// with <c>TryAdd</c> and an app only implements it to change the behavior.
/// </para>
/// <para>
/// Setting permissions replaces the stored set for that role and invalidates the cached snapshot, so
/// the edit is live on the next request in this process. Compiled permissions are reported but are
/// never touched by a set.
/// </para>
/// <para>
/// Three refusals guard the set, all validation failures: <c>SetRolePermissions.PermissionName.Required</c>
/// when the submitted set holds a blank name, <c>PermissionGrant.ManageRolesMustBeCompiled</c>
/// when it names the permission that gates this very surface, and
/// <c>PermissionGrant.UnknownPermission</c> when it names something outside
/// <see cref="GetCatalogAsync"/>.
/// </para>
/// <para>
/// A fourth guards privilege: when the caller supplies a ceiling predicate, a set that ADDS a permission
/// the caller does not hold is refused as forbidden with <c>UserAdministration.PrivilegeCeiling</c>,
/// the users-admin code. Only additions are checked, because the set replaces the whole stored list: an
/// operator may keep or remove a permission they do not hold, never grant one.
/// </para>
/// <para>
/// A set naming a role the host does not know answers not-found, before anything is validated or
/// written, and a set that cannot take the role's edit lock in time answers
/// <c>PermissionGrant.RoleBusy</c> (409 Conflict).
/// </para>
/// </remarks>
public interface IRoleAdministrationService
{
    /// <summary>
    /// Lists the host's roles, each with the permissions its registry compiles in and the permissions
    /// stored rows grant it.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One entry per known role, ordered by role name.</returns>
    Task<Result<IReadOnlyList<RolePermissionsResponse>>> ListRolesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one role's compiled and stored permissions.
    /// </summary>
    /// <param name="role">The role name, matched case-insensitively.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The role, or a not-found failure when the host knows no such role.</returns>
    Task<Result<RolePermissionsResponse>> GetRoleAsync(string role, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the closed sets a role editor renders: the roles this surface lists, and the
    /// permissions a stored grant may name.
    /// </summary>
    /// <remarks>
    /// The permission list is the COMPILED catalog. A stored grant can only pick out of it, so an
    /// editor built from this response can never submit something
    /// <see cref="SetStoredPermissionsAsync"/> would refuse as unknown.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The catalog, both lists sorted ordinally.</returns>
    Task<Result<PermissionCatalogResponse>> GetCatalogAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the stored permissions of one role and invalidates the cached snapshot.
    /// </summary>
    /// <param name="role">The role to edit.</param>
    /// <param name="permissions">
    /// The complete set of stored permissions the role should grant. Every entry must appear in
    /// <see cref="GetCatalogAsync"/>, and none of them may be blank or
    /// <c>AdministrationPermissions.ManageRoles</c>. An empty list removes every stored grant.
    /// </param>
    /// <param name="callerHoldsPermission">
    /// The privilege ceiling: answers whether the caller holds a permission. Every permission the set
    /// adds to the role's stored list (the submitted set minus the stored one, computed under the
    /// role's edit lock) must pass it. <see langword="null"/> applies no ceiling, which is for a trusted
    /// caller with no principal (a seeder or an operations script); the HTTP surface always supplies it.
    /// </param>
    /// <param name="changedBy">Optional principal name recorded on the rows this creates.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The role's state after the edit, or a failure.</returns>
    Task<Result<RolePermissionsResponse>> SetStoredPermissionsAsync(
        string role,
        IReadOnlyList<string> permissions,
        Func<string, bool>? callerHoldsPermission = null,
        string? changedBy = null,
        CancellationToken cancellationToken = default);
}
