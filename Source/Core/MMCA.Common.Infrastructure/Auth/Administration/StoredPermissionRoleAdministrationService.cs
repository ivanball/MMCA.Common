using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.Permissions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Infrastructure.Auth.Administration;

/// <summary>
/// The shipped <see cref="IRoleAdministrationService"/>: reports each role's compiled and stored
/// permissions, and replaces the stored half.
/// </summary>
/// <remarks>
/// <para>
/// It can ship complete because every half is framework-owned: <see cref="IPermissionRegistry"/>
/// answers what the code grants, <see cref="IPermissionCatalog"/> enumerates what the code CAN
/// grant, and <see cref="IPermissionGrantStore"/> holds what data grants. The role universe is the
/// catalog's roles, unioned with <c>Authentication:PermissionGrants:KnownRoles</c> and with every
/// role that already carries a stored grant, so a role reachable by any of the three routes is
/// listed exactly once.
/// </para>
/// <para>
/// <b>Three of the four refusals on a set</b> (the fourth, the privilege ceiling, follows). A blank
/// permission name is a malformed set, never a shorter one
/// (<c>SetRolePermissions.PermissionName.Required</c>): dropping it would read a list of blanks as the
/// empty list, which removes every stored grant of the role. The catalog is a closed list, so a
/// permission outside it is a typo rather than an intent (<c>PermissionGrant.UnknownPermission</c>). And
/// <see cref="AdministrationPermissions.ManageRoles"/> is refused outright
/// (<c>PermissionGrant.ManageRolesMustBeCompiled</c>): granting the key to this surface from inside
/// this surface makes the permission that guards it a matter of data, and a deleted row would then
/// lock every operator out of the screen that could restore it. A host that wants a role to
/// administer roles compiles that grant in.
/// </para>
/// <para>
/// <b>No operator grants more than they hold.</b> With a ceiling predicate supplied, every permission
/// the set ADDS (the submitted set minus the stored one, read under the role's lock) must be one the
/// caller holds, or the set is refused with <c>UserAdministration.PrivilegeCeiling</c> (403), the code
/// the users-admin ceiling answers with. Additions only: the request replaces the whole stored list, so
/// a full-set check would stop an operator from keeping or removing a permission they do not hold.
/// </para>
/// <para>
/// A set is a diff, not a truncate-and-insert: only the permissions that actually changed are written,
/// so an unchanged submission writes nothing and the <c>GrantedAt</c> stamps of untouched rows survive.
/// The snapshot is invalidated once, after the writes, so the edit is live on the next request in this
/// process.
/// </para>
/// <para>
/// <b>One edit per role at a time.</b> The diff is computed from a read, so two administrators
/// editing the same role at once would each diff against the rows before the other's writes, and one
/// set of revokes would be lost. A set therefore runs through <see cref="PermissionRoleEditUnit"/>:
/// under a per-role lock, with the read and every write inside one transaction, so a refusal or a
/// failure part-way through leaves no row written. A set that cannot take the lock within its wait
/// answers <c>PermissionGrant.RoleBusy</c> (409).
/// </para>
/// </remarks>
/// <param name="registry">The effective registry, whose answer includes the stored layer.</param>
/// <param name="catalog">The compiled universe: the roles listed and the permissions a set may name.</param>
/// <param name="store">The stored grants, which is what a set edits.</param>
/// <param name="cache">The cached stored grants, subtracted to report the compiled half alone.</param>
/// <param name="invalidator">Reloads the cached snapshot after an edit.</param>
/// <param name="settings">Bound settings, supplying the configured role list.</param>
/// <param name="editUnit">Runs each set exclusively per role and as one transaction, and records its removals.</param>
internal sealed class StoredPermissionRoleAdministrationService(
    IPermissionRegistry registry,
    IPermissionCatalog catalog,
    IPermissionGrantStore store,
    IPermissionGrantCache cache,
    IPermissionGrantCacheInvalidator invalidator,
    IOptions<PermissionGrantSettings> settings,
    PermissionRoleEditUnit editUnit) : IRoleAdministrationService
{
    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<RolePermissionsResponse>>> ListRolesAsync(
        CancellationToken cancellationToken = default)
    {
        var grants = await store.GetAllAsync(cancellationToken).ConfigureAwait(false);

        var storedByRole = grants
            .GroupBy(grant => grant.Role, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)[.. group.Select(grant => grant.Permission).Order(StringComparer.Ordinal)],
                StringComparer.OrdinalIgnoreCase);

        var roles = RoleUniverse(storedByRole.Keys);

        IReadOnlyList<RolePermissionsResponse> result =
        [
            .. roles.Select(role => new RolePermissionsResponse(
                role,
                CompiledPermissions(role),
                storedByRole.TryGetValue(role, out var stored) ? stored : []))
        ];

        return Result.Success(result);
    }

    /// <inheritdoc />
    public async Task<Result<PermissionCatalogResponse>> GetCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        var grants = await store.GetAllAsync(cancellationToken).ConfigureAwait(false);

        var roles = RoleUniverse(grants.Select(grant => grant.Role));

        // The permission half is the compiled catalog alone: it is the closed list a set may name,
        // and widening it with whatever happens to be stored would let one typo legitimize itself.
        return Result.Success(new PermissionCatalogResponse([.. roles], catalog.Permissions));
    }

    /// <inheritdoc />
    public async Task<Result<RolePermissionsResponse>> GetRoleAsync(
        string role,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return Result.Failure<RolePermissionsResponse>(RoleNotFound(role));
        }

        var canonicalRole = CanonicalRole(role);
        var stored = await store.GetPermissionsAsync(canonicalRole, cancellationToken).ConfigureAwait(false);
        var compiled = CompiledPermissions(canonicalRole);

        if (!IsKnownRole(canonicalRole, stored, compiled))
        {
            return Result.Failure<RolePermissionsResponse>(RoleNotFound(role));
        }

        return Result.Success(new RolePermissionsResponse(canonicalRole, compiled, stored));
    }

    /// <inheritdoc />
    public async Task<Result<RolePermissionsResponse>> SetStoredPermissionsAsync(
        string role,
        IReadOnlyList<string> permissions,
        Func<string, bool>? callerHoldsPermission = null,
        string? changedBy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(permissions);

        if (string.IsNullOrWhiteSpace(role))
        {
            return Result.Failure<RolePermissionsResponse>(RoleNotFound(role));
        }

        // Every read, write, lock and invalidation below uses the one canonical spelling, so a route
        // value cased differently from the stored rows cannot write a second casing beside them,
        // revoke nothing on a case-sensitive collation, or take a second lock beside the first.
        var canonicalRole = CanonicalRole(role);

        // Once the set has passed its checks, the invalidation runs on every exit, after the unit has
        // committed or rolled back, so this process never keeps serving a snapshot the database no
        // longer matches. A refused or busy set wrote nothing and invalidates nothing.
        var reachedWrites = new StrongBox<bool>();
        try
        {
            return await editUnit
                .RunAsync(
                    canonicalRole,
                    role,
                    ct => ApplySetAsync(new SetRequest(role, canonicalRole, permissions, callerHoldsPermission, changedBy), reachedWrites, ct),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (reachedWrites.Value)
            {
                await invalidator.InvalidateAsync(canonicalRole, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The body of a set, run under the role's lock inside one transaction: the existence check, the
    /// four refusals, then the diff's grants and revokes. A failure result rolls the unit back.
    /// </summary>
    /// <param name="request">The set as the caller submitted it, with the role's canonical spelling.</param>
    /// <param name="reachedWrites">Set once the checks have passed and the writes begin.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The role's permissions after the set, or the refusal.</returns>
    private async Task<Result<RolePermissionsResponse>> ApplySetAsync(
        SetRequest request,
        StrongBox<bool> reachedWrites,
        CancellationToken cancellationToken)
    {
        var (role, canonicalRole, permissions, callerHoldsPermission, changedBy) = request;

        // The same existence rule GetRoleAsync applies, checked before anything is validated or
        // written: a set must not be the route by which a typo becomes a role, with an empty list
        // (answering success for a role that does not exist) or with a non-empty one (creating it).
        var current = await store.GetPermissionsAsync(canonicalRole, cancellationToken).ConfigureAwait(false);
        if (!IsKnownRole(canonicalRole, current, CompiledPermissions(canonicalRole)))
        {
            return Result.Failure<RolePermissionsResponse>(RoleNotFound(role));
        }

        if (permissions.Any(string.IsNullOrWhiteSpace))
        {
            return Result.Failure<RolePermissionsResponse>(Error.Validation(
                "SetRolePermissions.PermissionName.Required",
                "A permission name cannot be empty.",
                nameof(IRoleAdministrationService),
                role));
        }

        var desired = new HashSet<string>(permissions.Select(permission => permission.Trim()), StringComparer.Ordinal);
        var existing = new HashSet<string>(current, StringComparer.Ordinal);

        var refusal = RefuseSet(role, desired, existing, callerHoldsPermission);
        if (refusal is not null)
        {
            return Result.Failure<RolePermissionsResponse>(refusal);
        }

        // The writes share the unit's transaction, so a failure here rolls the earlier ones back.
        reachedWrites.Value = true;
        foreach (var permission in desired.Except(existing, StringComparer.Ordinal))
        {
            var granted = await store
                .GrantAsync(canonicalRole, permission, changedBy, cancellationToken)
                .ConfigureAwait(false);

            if (granted.IsFailure)
            {
                return Result.Failure<RolePermissionsResponse>(granted.Errors);
            }
        }

        foreach (var permission in existing.Except(desired, StringComparer.Ordinal))
        {
            var revoked = await store.RevokeAsync(canonicalRole, permission, cancellationToken).ConfigureAwait(false);
            if (revoked.IsFailure)
            {
                return Result.Failure<RolePermissionsResponse>(revoked.Errors);
            }

            await editUnit.RecordRemovalAsync(canonicalRole, permission, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<string> stored = [.. desired.Order(StringComparer.Ordinal)];

        return Result.Success(new RolePermissionsResponse(canonicalRole, CompiledPermissions(canonicalRole), stored));
    }

    /// <summary>
    /// The refusals on a set of named permissions, in order: the guarding permission named, a permission outside the
    /// catalog, then an added permission beyond the caller's ceiling. <see langword="null"/> when the
    /// set may be written.
    /// </summary>
    /// <param name="role">The role as the caller named it, for the error target.</param>
    /// <param name="desired">The submitted stored permissions, trimmed.</param>
    /// <param name="existing">The role's stored permissions, read under the lock.</param>
    /// <param name="callerHoldsPermission">The ceiling predicate, or <see langword="null"/> for none.</param>
    /// <returns>The refusal, or <see langword="null"/>.</returns>
    private Error? RefuseSet(
        string role,
        HashSet<string> desired,
        HashSet<string> existing,
        Func<string, bool>? callerHoldsPermission)
    {
        // Checked before the catalog test, and regardless of whether the host compiled this
        // permission in: the message has to name the real reason rather than "unknown".
        if (desired.Contains(AdministrationPermissions.ManageRoles))
        {
            return Error.Validation(
                "PermissionGrant.ManageRolesMustBeCompiled",
                $"\"{AdministrationPermissions.ManageRoles}\" cannot be granted by a stored row. It is the permission that guards this surface, so granting it from here would make access to role administration a matter of data, and deleting the row would lock every operator out of the screen that could restore it. Grant it in code, through the host's permission registry.",
                nameof(IRoleAdministrationService),
                role);
        }

        var unknown = desired
            .Except(catalog.Permissions, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        if (unknown.Count > 0)
        {
            return Error.Validation(
                "PermissionGrant.UnknownPermission",
                $"The host's permission catalog does not contain {string.Join(", ", unknown.Select(permission => $"\"{permission}\""))}. A stored grant may only name a permission the code already declares, so an endpoint actually checks it.",
                nameof(IRoleAdministrationService),
                role);
        }

        // Additions only, and the refusal names no permission (the users-admin ceiling's rule).
        var beyondCeiling = callerHoldsPermission is not null
            && desired.Except(existing, StringComparer.Ordinal).Any(permission => !callerHoldsPermission(permission));

        return beyondCeiling
            ? Error.Forbidden(
                PrivilegeCeilingCode,
                "You cannot grant this role a permission you do not hold.",
                nameof(IRoleAdministrationService),
                role)
            : null;
    }

    /// <summary>
    /// Every role this surface knows: the compiled catalog's, the configured
    /// <c>KnownRoles</c>, and the roles that already carry a stored grant, de-duplicated
    /// case-insensitively and ordered.
    /// </summary>
    /// <param name="rolesWithGrants">The roles named by stored rows.</param>
    /// <returns>The role universe, sorted.</returns>
    private SortedSet<string> RoleUniverse(IEnumerable<string> rolesWithGrants)
    {
        var roles = new SortedSet<string>(catalog.Roles, StringComparer.OrdinalIgnoreCase);
        roles.UnionWith(settings.Value.KnownRoles);
        roles.UnionWith(rolesWithGrants);

        return roles;
    }

    /// <summary>
    /// Whether a role belongs to the universe <see cref="RoleUniverse"/> lists: a catalog role, a
    /// configured <c>KnownRoles</c> entry, or a role that already carries a stored grant (plus a role
    /// the registry compiles permissions for).
    /// </summary>
    /// <remarks>
    /// A role the host has never named, never compiled a permission for and never granted one to
    /// does not exist as far as this surface is concerned. Reporting it as an empty role instead
    /// would make every typo look like a real role with nothing granted.
    /// </remarks>
    /// <param name="role">The role name.</param>
    /// <param name="stored">The role's stored grants.</param>
    /// <param name="compiled">The role's compiled permissions.</param>
    /// <returns><see langword="true"/> when the role exists for this surface.</returns>
    private bool IsKnownRole(string role, IReadOnlyList<string> stored, IReadOnlyList<string> compiled) =>
        compiled.Count > 0
        || RoleUniverse(stored.Count > 0 ? [role] : []).Contains(role);

    /// <summary>
    /// Resolves a role name to the one spelling the role universe knows it by, so a differently-cased
    /// route value reads, writes and revokes the same stored rows.
    /// </summary>
    /// <remarks>
    /// The lookup is the same universe <see cref="IsKnownRole"/> consults, folded case-insensitively:
    /// the catalog's spelling wins, then the configured <c>KnownRoles</c>. A role named by stored rows
    /// alone keeps the caller's (trimmed) spelling here, and the store folds it to the spelling
    /// already stored.
    /// </remarks>
    /// <param name="role">The role as the caller spelled it.</param>
    /// <returns>The canonical spelling.</returns>
    private string CanonicalRole(string role)
    {
        var trimmed = role.Trim();

        return RoleUniverse([]).TryGetValue(trimmed, out var canonical) ? canonical : trimmed;
    }

    /// <summary>
    /// The users-admin ceiling's code, reused so a client handles one privilege refusal for both
    /// administration surfaces (and one localized message).
    /// </summary>
    private const string PrivilegeCeilingCode = "UserAdministration.PrivilegeCeiling";

    private static Error RoleNotFound(string? role) => Error.NotFoundError(
        "Authorization.RoleNotFound",
        "The role was not found.",
        nameof(IRoleAdministrationService),
        role ?? string.Empty);

    /// <summary>
    /// The permissions the compiled registry grants a role.
    /// </summary>
    /// <remarks>
    /// Read through the SAME registry the authorization path uses, which is the layered one once
    /// stored grants are wired. The stored half is subtracted so the two lists this surface reports
    /// stay disjoint, and the read-only list really is only what the code grants.
    /// </remarks>
    /// <param name="role">The role name.</param>
    /// <returns>The compiled permissions, ordered.</returns>
    private IReadOnlyList<string> CompiledPermissions(string role) =>
        [.. registry.GetPermissions(role)
            .Except(cache.GetPermissions(role), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
        ];

    /// <summary>One set as the caller submitted it, carried into the locked unit.</summary>
    /// <param name="Role">The role as the caller named it, for the error target.</param>
    /// <param name="CanonicalRole">The role's canonical spelling.</param>
    /// <param name="Permissions">The desired stored permissions.</param>
    /// <param name="CallerHoldsPermission">The privilege ceiling, or <see langword="null"/> for none.</param>
    /// <param name="ChangedBy">The audit label for granted rows.</param>
    private sealed record SetRequest(
        string Role,
        string CanonicalRole,
        IReadOnlyList<string> Permissions,
        Func<string, bool>? CallerHoldsPermission,
        string? ChangedBy);
}
