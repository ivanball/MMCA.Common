using System.Globalization;
using System.Security.Claims;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Shared.Auth;

/// <summary>
/// Reads the framework's identity claims off a <see cref="ClaimsPrincipal"/>.
/// <para>
/// Tokens carry the user identifier in the standard <c>sub</c> claim only. That single value reaches
/// readers under two different claim types depending on the pipeline that produced the principal: the
/// JWT bearer handler maps inbound <c>sub</c> onto
/// <see cref="ClaimTypes.NameIdentifier"/>, while a handler that materializes an identity straight from
/// a token's claims (the session-cookie handler) leaves the raw <c>sub</c> in place. Every framework
/// reader goes through <see cref="FindUserIdValue"/> so both shapes resolve identically, and a consumer
/// that changes its claim mapping does not silently lose the current user.
/// </para>
/// </summary>
public static class ClaimsPrincipalExtensions
{
    /// <summary>
    /// Returns the raw user-identifier claim value (<c>sub</c>, falling back to the mapped
    /// <see cref="ClaimTypes.NameIdentifier"/>), or <see langword="null"/> when the principal carries
    /// neither.
    /// </summary>
    /// <param name="principal">The principal to read; a null principal yields null.</param>
    public static string? FindUserIdValue(this ClaimsPrincipal? principal) =>
        principal?.FindFirst(AuthClaimTypes.Subject)?.Value
        ?? principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    /// <summary>
    /// Returns the email claim value (the mapped <see cref="ClaimTypes.Email"/>, falling back to the raw
    /// <c>email</c>), or <see langword="null"/> when the principal carries neither. A blank value counts
    /// as absent, so the next claim type is tried.
    /// </summary>
    /// <param name="principal">The principal to read; a null principal yields null.</param>
    public static string? FindEmail(this ClaimsPrincipal? principal) =>
        principal.FindNonBlankValue(ClaimTypes.Email)
        ?? principal.FindNonBlankValue("email");

    /// <summary>
    /// Returns the display-name claim value (the mapped <see cref="ClaimTypes.Name"/>, falling back to
    /// the raw <c>name</c> and then to <c>unique_name</c>, the short form the token writer gives
    /// <see cref="ClaimTypes.Name"/>), or <see langword="null"/> when the principal carries none of them.
    /// A blank value counts as absent, so the next claim type is tried.
    /// </summary>
    /// <param name="principal">The principal to read; a null principal yields null.</param>
    public static string? FindDisplayName(this ClaimsPrincipal? principal) =>
        principal.FindNonBlankValue(ClaimTypes.Name)
        ?? principal.FindNonBlankValue("name")
        ?? principal.FindNonBlankValue("unique_name");

    /// <summary>
    /// Returns the user identifier parsed into <c>UserIdentifierType</c>, or <see langword="null"/>
    /// when the claim is absent or unparsable.
    /// </summary>
    /// <remarks>
    /// Parsing goes through <see cref="IParsable{TSelf}"/> in the invariant culture, matching the
    /// writer (claims are formatted with <see cref="CultureInfo.InvariantCulture"/>) and staying
    /// correct if the solution-wide identifier alias changes shape.
    /// </remarks>
    /// <param name="principal">The principal to read; a null principal yields null.</param>
    public static UserIdentifierType? GetUserId(this ClaimsPrincipal? principal)
    {
        var value = principal.FindUserIdValue();
        return UserIdentifierType.TryParse(value, CultureInfo.InvariantCulture, out var userId) ? userId : null;
    }

    /// <summary>
    /// Returns every role value the principal carries, regardless of how the authentication
    /// pipeline mapped the role claim: the standard <see cref="ClaimTypes.Role"/> URI, or the raw
    /// <c>role</c>/<c>roles</c> claim an identity provider emits when inbound-claim mapping is off.
    /// </summary>
    /// <remarks>
    /// SECURITY: this is the framework's ONE definition of "the caller's roles". A reader that uses
    /// the narrower BCL <see cref="ClaimsPrincipal.IsInRole(string)"/> sees only the identity's own
    /// role claim type, so it can disagree with the authorization handler about who is privileged,
    /// and a check built on that disagreement (a cache bypass, an elevated payload) silently fails
    /// open. Every role read that gates access goes through here; the UI NavMenu's BCL
    /// <c>IsInRole</c> calls only decide which nav links are shown, not what the caller may do.
    /// </remarks>
    /// <param name="principal">The principal to read; a null principal yields an empty sequence.</param>
    public static IEnumerable<string> GetRoleValues(this ClaimsPrincipal? principal) =>
        principal is null
            ? []
            : principal.Claims
                .Where(claim => claim.IsRoleClaim())
                .Select(claim => claim.Value);

    /// <summary>
    /// Whether <paramref name="claim"/> is a role claim under one of the spellings
    /// <see cref="GetRoleValues"/> reads: the standard <see cref="ClaimTypes.Role"/> URI, or the raw
    /// <c>role</c>/<c>roles</c> claim.
    /// </summary>
    /// <remarks>
    /// SECURITY: the ONE role-claim predicate. Every reader that classifies claims as roles (the
    /// current-user service, feature targeting, multi-factor role withholding) goes through it, so
    /// none of them can drift from what the authorization handler treats as a role.
    /// </remarks>
    /// <param name="claim">The claim to classify; a null claim is not a role claim.</param>
    /// <param name="includeIdentityRoleClaimType">
    /// Also match the claim type the claim's own identity names as its role claim type
    /// (<see cref="ClaimsIdentity.RoleClaimType"/>, what <see cref="ClaimsPrincipal.IsInRole(string)"/>
    /// reads). A reader that removes role claims sets it, so a role the BCL check would still see
    /// cannot stay behind.
    /// </param>
    /// <returns><see langword="true"/> when the claim is a role claim.</returns>
    public static bool IsRoleClaim(this Claim? claim, bool includeIdentityRoleClaimType = false)
    {
        if (claim is null)
        {
            return false;
        }

        if (string.Equals(claim.Type, ClaimTypes.Role, StringComparison.Ordinal)
            || string.Equals(claim.Type, "role", StringComparison.Ordinal)
            || string.Equals(claim.Type, "roles", StringComparison.Ordinal))
        {
            return true;
        }

        return includeIdentityRoleClaimType
            && string.Equals(claim.Type, claim.Subject?.RoleClaimType, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the principal holds <paramref name="role"/> under any of the claim types
    /// <see cref="GetRoleValues"/> reads, compared case-insensitively.
    /// </summary>
    /// <param name="principal">The principal to read; a null principal holds no role.</param>
    /// <param name="role">The role name to look for.</param>
    public static bool HasRole(this ClaimsPrincipal? principal, string role) =>
        !string.IsNullOrEmpty(role)
        && principal.GetRoleValues().Contains(role, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the principal carries an <see cref="AuthClaimTypes.Permission"/> claim granting
    /// <paramref name="permission"/> outright, independently of the roles it holds.
    /// </summary>
    /// <remarks>
    /// SECURITY: this is the framework's ONE definition of "the token itself grants this
    /// permission". Both authorization gates read it, the HTTP policy handler and the CQRS pipeline
    /// gate, so a grant the minting host stored and emitted as a claim cannot be honored at one
    /// boundary and denied at the other: in a multi-service deployment the claim is the only way
    /// such a grant reaches a service that does not own the grant table. It is additive, never a
    /// denial, so a principal without the claim still passes on a role the registry grants.
    /// </remarks>
    /// <param name="principal">The principal to read; a null principal holds no permission.</param>
    /// <param name="permission">The permission name to look for, compared ordinally.</param>
    /// <returns><see langword="true"/> when the principal carries a matching claim.</returns>
    public static bool HasPermissionClaim(this ClaimsPrincipal? principal, string permission) =>
        !string.IsNullOrEmpty(permission)
        && principal is not null
        && principal.HasClaim(AuthClaimTypes.Permission, permission);

    /// <summary>
    /// Whether the principal holds <paramref name="permission"/>: it is authenticated AND either carries
    /// the permission as a claim (<see cref="HasPermissionClaim"/>) or holds a role
    /// <paramref name="permissionRegistry"/> grants it to (stored grants included, when the host layers
    /// them into its registry).
    /// </summary>
    /// <remarks>
    /// SECURITY: this is the framework's ONE registry-OR-claim rule. The HTTP permission policy handler,
    /// the CQRS authorization gate, the admin privilege ceilings and the output-cache bypass all evaluate
    /// it, and an app that gates in code (a gRPC service, a handler that widens a read for a privileged
    /// caller) calls it rather than re-spelling the two legs, so a grant honored at one boundary cannot
    /// be denied at another. An unauthenticated principal holds nothing, whatever claims it carries.
    /// </remarks>
    /// <param name="principal">The principal to read; a null principal holds no permission.</param>
    /// <param name="permissionRegistry">
    /// The host's role-to-permission registry, or <see langword="null"/> when the host registered none
    /// (the permission claim alone then decides).
    /// </param>
    /// <param name="permission">The permission name to look for.</param>
    /// <returns><see langword="true"/> when the principal holds <paramref name="permission"/>.</returns>
    public static bool HoldsPermission(
        this ClaimsPrincipal? principal,
        IPermissionRegistry? permissionRegistry,
        string permission) =>
        principal?.Identity?.IsAuthenticated == true
        && (principal.HasPermissionClaim(permission)
            || permissionRegistry?.HasPermission(principal.GetRoleValues(), permission) == true);

    /// <summary>
    /// Returns the refresh-session identifier the token was minted for (the <c>sid</c> claim), or
    /// <see langword="null"/> when the principal carries none or carries an unparsable value.
    /// </summary>
    /// <remarks>
    /// Null is an ordinary answer, not an error: tokens issued before <c>sid</c> shipped carry no
    /// such claim, and every reader treats its absence as "the caller's own session is unknown" (a
    /// device list simply marks no row as current). Nothing authenticates on this value.
    /// </remarks>
    /// <param name="principal">The principal to read; a null principal yields null.</param>
    public static Guid? FindSessionId(this ClaimsPrincipal? principal)
    {
        var value = principal?.FindFirst(AuthClaimTypes.SessionId)?.Value;
        return Guid.TryParse(value, CultureInfo.InvariantCulture, out var sessionId) ? sessionId : null;
    }

    /// <summary>
    /// Whether the token behind this principal was minted after a second authentication factor was
    /// presented, that is whether it carries an <see cref="AuthClaimTypes.MultiFactor"/> claim.
    /// </summary>
    /// <remarks>
    /// SECURITY: presence is the whole test, and absence denies rather than falling back to a role
    /// check. Only the framework's sign-in flow stamps the claim, and only after a second factor
    /// verified (a one-time or recovery code, or a passkey assertion, which is multi-factor by
    /// itself), so a caller cannot reach a multi-factor-gated use case with a token minted before the
    /// account turned two-factor on.
    /// </remarks>
    /// <param name="principal">The principal to read; a null principal has no second factor.</param>
    /// <returns><see langword="true"/> when the principal carries the claim.</returns>
    public static bool HasMultiFactor(this ClaimsPrincipal? principal) =>
        principal?.FindFirst(AuthClaimTypes.MultiFactor) is not null;

    /// <summary>
    /// Returns <see langword="true"/> when the principal comes from a view-as token
    /// (<see cref="AuthClaimTypes.ViewAsActor"/> is present), which makes the request read-only.
    /// </summary>
    /// <param name="principal">The principal to inspect; <see langword="null"/> yields <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when the principal carries the view-as actor claim.</returns>
    public static bool IsViewAs(this ClaimsPrincipal? principal) =>
        principal?.FindFirst(AuthClaimTypes.ViewAsActor) is not null;

    /// <summary>
    /// Returns the method that satisfied the second-factor challenge (the value of the
    /// <see cref="AuthClaimTypes.MultiFactor"/> claim), or <see langword="null"/> when the principal
    /// carries no such claim.
    /// </summary>
    /// <param name="principal">The principal to read; a null principal yields null.</param>
    /// <returns>The method name, or <see langword="null"/>.</returns>
    public static string? FindMultiFactorMethod(this ClaimsPrincipal? principal) =>
        principal?.FindFirst(AuthClaimTypes.MultiFactor)?.Value;

    /// <summary>
    /// Returns the roles withheld from this request's principal until the account signs in with a
    /// second factor (the <see cref="AuthClaimTypes.MultiFactorWithheldRole"/> markers), or an empty
    /// list when none was withheld.
    /// </summary>
    /// <remarks>
    /// A withheld role is not held: <see cref="GetRoleValues"/> and <see cref="HasRole"/> do not see it.
    /// This member exists so a caller can say "set up two-factor authentication to use this role"
    /// instead of treating the account as one without the role.
    /// </remarks>
    /// <param name="principal">The principal to read; a null principal yields an empty list.</param>
    /// <returns>The withheld roles, in the order they were recorded.</returns>
    public static IReadOnlyList<string> GetMultiFactorWithheldRoles(this ClaimsPrincipal? principal) =>
        principal is null
            ? []
            : [.. principal.FindAll(AuthClaimTypes.MultiFactorWithheldRole).Select(claim => claim.Value)];

    /// <summary>
    /// Whether a role was withheld from this request's principal until the account signs in with a
    /// second factor, that is whether it carries an <see cref="AuthClaimTypes.MultiFactorWithheldRole"/>
    /// marker.
    /// </summary>
    /// <param name="principal">The principal to read; a null principal has no withheld role.</param>
    /// <returns><see langword="true"/> when at least one role was withheld.</returns>
    public static bool HasMultiFactorWithheldRole(this ClaimsPrincipal? principal) =>
        principal?.FindFirst(AuthClaimTypes.MultiFactorWithheldRole) is not null;

    /// <summary>
    /// Returns the instant of the interactive sign-in the token descends from (the
    /// <see cref="AuthClaimTypes.AuthTime"/> claim, Unix seconds), or <see langword="null"/> when the
    /// principal carries none (a token minted before the claim shipped, or a view-as token).
    /// </summary>
    /// <remarks>
    /// Reads the raw <c>auth_time</c> first and falls back to <see cref="ClaimTypes.AuthenticationInstant"/>,
    /// the type the JWT bearer handler's inbound claim map renames it to, for the reason
    /// <see cref="FindUserIdValue"/> reads two shapes.
    /// </remarks>
    /// <param name="principal">The principal to read; a null principal yields null.</param>
    /// <returns>The sign-in instant, or <see langword="null"/>.</returns>
    public static DateTimeOffset? FindAuthTime(this ClaimsPrincipal? principal)
    {
        var value = principal?.FindFirst(AuthClaimTypes.AuthTime)?.Value
            ?? principal?.FindFirst(ClaimTypes.AuthenticationInstant)?.Value;

        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    private static string? FindNonBlankValue(this ClaimsPrincipal? principal, string claimType) =>
        principal?.FindFirst(claimType)?.Value is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
}
