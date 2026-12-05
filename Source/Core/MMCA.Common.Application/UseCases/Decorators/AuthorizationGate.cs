using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// The authorization decision the command and query authorization decorators share: the
/// <see cref="IRequiresPermission"/> capability check.
/// </summary>
/// <remarks>
/// Factored out so the two decorators cannot drift: they differ only in which generic parameter names
/// the request, and a rule enforced on commands but not on queries is exactly the kind of gap that
/// reads as working until someone moves a use case from one to the other.
/// </remarks>
internal static class AuthorizationGate
{
    /// <summary>
    /// Evaluates the capability gate against one request.
    /// </summary>
    /// <param name="request">The command or query.</param>
    /// <param name="currentUser">The caller.</param>
    /// <param name="permissionRegistry">The host's permission registry.</param>
    /// <param name="requestTypeName">The request type name, used in the error payload and the metric.</param>
    /// <returns>
    /// <see langword="null"/> when the request may run, or the <see cref="ErrorType.Forbidden"/>
    /// failure to short-circuit with. The denial metric is recorded here, so a caller only has to
    /// shape the failure.
    /// </returns>
    /// <remarks>
    /// The capability check is <see cref="ClaimsPrincipalExtensions.HoldsPermission"/>, the rule the HTTP
    /// policy handler evaluates: an authenticated principal holding a role the host's registry maps to
    /// the permission, or carrying an <see cref="AuthClaimTypes.Permission"/> claim itself.
    /// The claim is what carries a stored grant across a service boundary, since only the minting host
    /// reads the grant table, so checking the registry alone would deny in one service what the endpoint
    /// policy allows in another. A restored outbox or broker origin is an authenticated principal
    /// (<c>AmbientOrigin</c>), so deferred work passes the authentication leg as the request did.
    /// </remarks>
    internal static Error? Evaluate(
        object? request,
        ICurrentUserService currentUser,
        IPermissionRegistry permissionRegistry,
        string requestTypeName)
    {
        if (request is IRequiresPermission requiresPermission
            && !currentUser.User.HoldsPermission(permissionRegistry, requiresPermission.Permission))
        {
            CqrsMetrics.RecordAuthorizationDenied(requestTypeName);

            return Error.Forbidden(
                "Authorization.PermissionDenied",
                $"The current user does not hold the '{requiresPermission.Permission}' permission.",
                source: requestTypeName);
        }

        return null;
    }
}
