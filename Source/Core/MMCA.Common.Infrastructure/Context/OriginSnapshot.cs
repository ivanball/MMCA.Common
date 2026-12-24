using System.Security.Claims;

namespace MMCA.Common.Infrastructure.Context;

/// <summary>
/// The origin a background hop restored, or the one of the scope whose events an in-process dispatch
/// is handling, as published on the async flow (<see cref="AmbientOrigin.Current"/>).
/// </summary>
/// <param name="UserId">The captured user id, or null for system-raised work and for a dispatch in a request.</param>
/// <param name="UserRoles">The captured roles as a comma-separated list, or null.</param>
/// <param name="UserPermissions">
/// The captured permission claims as a JSON array, or as a JSON object when they carry view-as claims
/// or a row signature (see <see cref="OriginClaims"/>), or null.
/// </param>
/// <param name="TenantId">The tenant the restored or saving scope runs as, or null.</param>
/// <param name="CorrelationId">The correlation id the restored or saving scope carries, or null.</param>
/// <param name="AuthenticationType">The authentication type stamped on a rebuilt identity.</param>
/// <param name="IsOutsideAHop">
/// Whether an in-process dispatch with no background hop around it published this origin (a web
/// request, for example). It then carries no user, and neither does a dispatch nested in it, so a
/// handler's scope reads through to the HTTP principal at any depth.
/// </param>
internal sealed record OriginSnapshot(
    UserIdentifierType? UserId,
    string? UserRoles,
    string? UserPermissions,
    string? TenantId,
    string? CorrelationId,
    string AuthenticationType,
    bool IsOutsideAHop = false)
{
    /// <summary>Rebuilds the captured principal, or null when no user was captured.</summary>
    /// <returns>The principal, or null.</returns>
    public ClaimsPrincipal? BuildPrincipal() => AmbientOrigin.BuildPrincipal(UserId, UserRoles, UserPermissions, AuthenticationType);
}
