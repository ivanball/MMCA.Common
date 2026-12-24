using System.Security.Claims;

namespace MMCA.Common.Infrastructure.Context;

/// <summary>
/// A per-scope carrier for a principal that did not arrive over HTTP, read by
/// <see cref="ImpersonatingCurrentUserService"/>.
/// <para>
/// The framework's <see cref="CurrentUserService"/> answers entirely from
/// <c>IHttpContextAccessor</c>, so a background execution has no principal at all: an
/// <c>IRequiresPermission</c> command would be denied and every write it made would be stamped with
/// the audit interceptor's system sentinel. Every background hop (an internal command, an outbox
/// row, a broker message) sets the principal it captured here through <see cref="AmbientOrigin"/>,
/// before it resolves the handler, so the deferred execution sees exactly the identity the
/// originating request had.
/// </para>
/// </summary>
/// <remarks>
/// Scoped, and written only by a background hop restoring a captured identity. Nothing in the
/// request pipeline ever writes to it, so an HTTP request resolves an empty carrier and reads
/// straight through to the HTTP principal. The principal itself is never an ambient value: a scope
/// created while a hop is being delivered (a handler opening its own scope from the root factory)
/// reads the published origin (<see cref="AmbientOrigin.Current"/>) ONCE, at construction,
/// and owns its copy from then on. Nothing is shared or mutated across scopes, which is the leak a
/// live ambient override would have caused; the published origin is withdrawn when the hop's row or
/// message is done. An event dispatched in-process inside a hop publishes the user of the scope that
/// saved; one dispatched in an HTTP request publishes no user, so its handlers' scopes also read
/// straight through to the HTTP principal, with every claim.
/// </remarks>
internal sealed class ScopedUserOverride
{
    /// <summary>Gets the principal to act as for this scope, or null to read through to HTTP.</summary>
    public ClaimsPrincipal? Principal { get; private set; } = AmbientOrigin.Current?.BuildPrincipal();

    /// <summary>
    /// Sets the principal this scope acts as. Called before any handler is resolved.
    /// </summary>
    /// <param name="principal">The principal to act as.</param>
    public void Set(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        Principal = principal;
    }

    /// <summary>
    /// Drops any principal previously set, so the scope reads back through to its ambient identity.
    /// <para>
    /// Reached through <c>AmbientOrigin</c> when a restored origin carries no user (a row or message
    /// raised by the system). The outbox processor opens a fresh scope per row, but this override is
    /// seeded at construction from the ambient origin flowing at that moment, so without an explicit
    /// clear a system-raised row could still act as whatever principal that flow carried.
    /// </para>
    /// </summary>
    public void Clear() => Principal = null;
}
