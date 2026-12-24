using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Infrastructure.Context;

/// <summary>
/// The one place the framework snapshots and restores the ambient request context around a hop it
/// cannot stay on the same call stack for: a deferred command, an outbox row, a broker message.
/// <para>
/// Every such hop captures the same five values (user id, roles, permission claims, tenant,
/// correlation id; a view-as caller's marker travels with the permissions) and
/// restores them the same way, so the capture and the restore live here rather than once per
/// mechanism: a single helper keeps one hop from carrying them while another carries none.
/// </para>
/// An event handled in the process that raised it crosses no hop: see <see cref="PublishSaver"/>.
/// </summary>
internal static class AmbientOrigin
{
    /// <summary>
    /// The origin published by the hop or in-process dispatch running on this async flow, or null.
    /// </summary>
    private static readonly AsyncLocal<OriginSnapshot?> CurrentOrigin = new();

    /// <summary>
    /// Gets the origin of the innermost background hop or in-process event dispatch running on this
    /// async flow, or null when there is none (an HTTP request or a background service while it runs
    /// no event handler). The three scoped carriers read it once, at construction, so a scope a
    /// handler opens for itself from the root factory still runs as the original interaction.
    /// </summary>
    internal static OriginSnapshot? Current => CurrentOrigin.Value;

    /// <summary>
    /// Column width of every stored roles list (<c>InternalCommands.UserRoles</c> and
    /// <c>OutboxMessages.UserRoles</c>); a longer list keeps only the whole roles that fit.
    /// </summary>
    internal const int MaxRolesLength = 512;

    /// <summary>
    /// Flattens the principal's roles to the comma-separated form the row and the message header
    /// both carry. A delimited value keeps the schema free of a child table for what is almost
    /// always one role, and the reader rebuilds them as claims.
    /// </summary>
    /// <remarks>
    /// Null-tolerant even though <c>ICurrentUserService.Roles</c> is declared non-nullable, for the
    /// reason that interface's own remarks give: <c>Roles</c> is a default interface member, so it
    /// runs against every implementation including hand-written doubles and mocks that stub only the
    /// properties a caller touches. A null there must read as "no roles", never as a capture that
    /// throws inside a save.
    /// </remarks>
    /// <param name="roles">The roles held by the capturing principal.</param>
    /// <returns>
    /// The comma-separated list, or null when there are none. A list wider than the column keeps
    /// only the whole leading roles that fit: cutting a name mid-word would restore a role nobody
    /// holds (and lose the real one), so trailing roles are dropped instead.
    /// </returns>
    internal static string? FlattenRoles(IEnumerable<string>? roles)
    {
        if (roles is null)
        {
            return null;
        }

        string[] materialized = [.. roles];

        if (materialized.Length == 0)
        {
            return null;
        }

        var joined = string.Join(',', materialized);
        if (joined.Length <= MaxRolesLength)
        {
            return joined;
        }

        var fits = 0;
        var length = 0;
        foreach (var role in materialized)
        {
            var needed = role.Length + (fits > 0 ? 1 : 0);
            if (length + needed > MaxRolesLength)
            {
                break;
            }

            length += needed;
            fits++;
        }

        return fits == 0 ? null : string.Join(',', materialized, 0, fits);
    }

    /// <summary>
    /// Captures the principal's <see cref="AuthClaimTypes.Permission"/> claims, and for a view-as
    /// caller its view-as claims, in the form the <c>UserPermissions</c> columns and the
    /// <c>MMCA-User-Permissions</c> header carry (see <see cref="OriginClaims"/>).
    /// </summary>
    /// <param name="principal">The capturing principal, or null.</param>
    /// <returns>The captured value, or null when there is nothing to carry.</returns>
    internal static string? FlattenPermissions(ClaimsPrincipal? principal) => OriginClaims.Flatten(principal);

    /// <summary>
    /// Reads back the permission names <see cref="FlattenPermissions"/> wrote. A malformed value
    /// yields none (the deferred work is then authorized by its roles alone, never by more than was
    /// captured).
    /// </summary>
    /// <param name="userPermissions">The stored value, or null.</param>
    /// <returns>The permission names.</returns>
    internal static IReadOnlyList<string> ParsePermissions(string? userPermissions) =>
        OriginClaims.Parse(userPermissions).Permissions;

    /// <summary>
    /// Rebuilds a captured principal: the user id as the standard <c>sub</c> claim, each stored role
    /// as a role claim and each stored permission as an <see cref="AuthClaimTypes.Permission"/>
    /// claim, which is what <c>ClaimsPrincipalExtensions</c> and both halves of the authorization
    /// gate read, so deferred work is granted exactly as the inline request was; a view-as capture
    /// also gets back its view-as claims, so it stays read-only. Returns null when
    /// nothing was captured, so the execution stays anonymous rather than inventing an identity.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The <c>mfa</c> claim is intentionally not propagated.</b> A step-up proves a live
    /// interaction at the moment it happened; deferred work (an internal command, an outbox row, a
    /// broker message) runs later, without that person present, so it never inherits the proof. Work
    /// that needs a second factor therefore cannot run deferred: run it inline, inside the request
    /// that carried the step-up.
    /// </para>
    /// </remarks>
    /// <param name="userId">The captured user id, or null for system-raised work.</param>
    /// <param name="userRoles">The captured roles as a comma-separated list, or null.</param>
    /// <param name="userPermissions">The captured claims as written by <see cref="FlattenPermissions"/>, or null.</param>
    /// <param name="authenticationType">
    /// The authentication type stamped on the rebuilt identity. It is what makes
    /// <c>IsAuthenticated</c> true (without one the principal reads as anonymous no matter how many
    /// claims it carries), and it names the hop the identity came back from.
    /// </param>
    /// <returns>The rebuilt principal, or null when no user was captured.</returns>
    internal static ClaimsPrincipal? BuildPrincipal(
        UserIdentifierType? userId,
        string? userRoles,
        string? userPermissions,
        string authenticationType)
    {
        if (userId is not { } id)
        {
            return null;
        }

        List<Claim> claims =
        [
            new Claim(AuthClaimTypes.Subject, id.ToString(CultureInfo.InvariantCulture)),
        ];

        if (userRoles is { Length: > 0 } roles)
        {
            claims.AddRange(roles
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(role => new Claim(ClaimTypes.Role, role)));
        }

        // The permissions, and a view-as caller's act_sub and vag, so a deferred command is refused
        // by ViewAsCommandDecorator exactly as the inline one was (ADR-137).
        claims.AddRange(OriginClaims.Parse(userPermissions).ToClaims());

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType));
    }

    /// <summary>
    /// Restores a captured context onto <paramref name="services"/> so the work that follows sees
    /// the identity, tenant and correlation id the original interaction had.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Overwrite, never accumulate.</b> The principal is set or cleared on every call, so a scope
    /// reused across several messages cannot let one message's user answer for the next. The
    /// correlation id is likewise overwritten whenever the message carries one.
    /// </para>
    /// <para>
    /// <b>The tenant is the one value that cannot be overwritten.</b> <see cref="ITenantContext"/> is
    /// single-valued for the life of a scope by contract, because a scope whose tenant changed
    /// mid-flight has already read rows under the previous one. A scope that already resolved the SAME
    /// tenant (a database-per-tenant target) is left as is; one that resolved a DIFFERENT tenant makes
    /// the restore throw <see cref="InvalidOperationException"/> before any principal is installed,
    /// because running the captured user's work under another tenant's filter is never right.
    /// </para>
    /// <para>
    /// Every service is resolved with <c>GetService</c>. A host that registered
    /// <c>AddInfrastructure</c> has all three, and a bare provider (a directly-constructed test
    /// fixture) simply restores nothing rather than failing the hop.
    /// </para>
    /// <para>
    /// <b>Scopes opened inside the hop inherit it.</b> Integration event handlers are singletons
    /// that open their own scope from the ROOT factory (<c>ScopedIntegrationEventHandlerBase</c>),
    /// a scope that never sees this restore. The restored values are therefore also published as
    /// <see cref="Current"/> on the async flow until the returned handle is disposed, and
    /// <see cref="TenantContext"/>, <see cref="ScopedUserOverride"/> and
    /// <see cref="CorrelationContext"/> seed themselves from it when constructed. The published
    /// tenant and correlation id are the ones the restored scope ends up with, so a scope whose
    /// tenant was already fixed (a database-per-tenant target) hands down that tenant. An explicit
    /// <c>CreateTenantScope</c> target inside the hop wins over the published tenant (see
    /// <see cref="Suppress"/>).
    /// </para>
    /// </remarks>
    /// <param name="services">The scope to restore the context onto.</param>
    /// <param name="userId">The captured user id, or null.</param>
    /// <param name="userRoles">The captured roles as a comma-separated list, or null.</param>
    /// <param name="userPermissions">The captured permission claims (see <see cref="FlattenPermissions"/>), or null.</param>
    /// <param name="tenantId">The captured tenant, or null.</param>
    /// <param name="correlationId">The captured correlation id, or null.</param>
    /// <param name="authenticationType">The authentication type to stamp on the rebuilt identity.</param>
    /// <returns>
    /// A handle that puts back the previously published origin; dispose it when the hop's work for
    /// this message or row is done, so the next one cannot inherit it.
    /// </returns>
    internal static IDisposable Restore(
        IServiceProvider services,
        UserIdentifierType? userId,
        string? userRoles,
        string? userPermissions,
        string? tenantId,
        string? correlationId,
        string authenticationType)
    {
        // Withdraw any enclosing origin while this one is restored: a carrier constructed below
        // belongs to this hop and must not seed itself from the previous one.
        var previous = CurrentOrigin.Value;
        CurrentOrigin.Value = null;

        // Tenant first: it routes the scoped context factory to the right database, and every
        // repository resolved afterwards reads its query filter from it. A mismatch throws before
        // any principal is installed; the enclosing origin is put back so the throw leaves the flow
        // as it found it.
        try
        {
            RestoreTenant(services, tenantId);
        }
        catch (InvalidOperationException)
        {
            CurrentOrigin.Value = previous;
            throw;
        }

        RestorePrincipal(services, BuildPrincipal(userId, userRoles, userPermissions, authenticationType));

        var correlationContext = services.GetService<ICorrelationContext>();
        if (correlationId is { Length: > 0 } correlation)
        {
            correlationContext?.SetCorrelationId(correlation);
        }

        CurrentOrigin.Value = new OriginSnapshot(
            userId,
            userRoles,
            userPermissions,
            services.GetService<ITenantContext>()?.TenantId ?? NullIfEmpty(tenantId),
            correlationContext?.CorrelationId ?? NullIfEmpty(correlationId),
            authenticationType);

        return new RestoreHandle(previous);
    }

    /// <summary>
    /// Restores the origin captured on an outbox or internal-command row after verifying its signature
    /// (STRIDE-S-001/T-001, see <see cref="OriginSigner"/>). A row whose origin is refused under an
    /// enforced <c>MessageBus:OriginSigning</c> runs with no user and none of the row's tenant (the signer
    /// logs the Error); a scope opened for a tenant's own database keeps that database's tenant. Every
    /// other row restores exactly as <see cref="Restore"/> does. A scope with no signer
    /// registered (a directly-constructed test fixture) restores without checking.
    /// </summary>
    /// <param name="services">The scope to restore the context onto.</param>
    /// <param name="hop">The row's hop.</param>
    /// <param name="rowId">The row id.</param>
    /// <param name="rowType">The stored event or command type.</param>
    /// <param name="payload">The stored payload.</param>
    /// <param name="userId">The captured user id, or null.</param>
    /// <param name="userRoles">The captured roles, or null.</param>
    /// <param name="userPermissions">The captured permissions value, signature included, or null.</param>
    /// <param name="tenantId">The captured tenant, or null.</param>
    /// <param name="correlationId">The captured correlation id, or null.</param>
    /// <param name="authenticationType">The authentication type to stamp on the rebuilt identity.</param>
    /// <returns>The handle <see cref="Restore"/> returns.</returns>
    internal static IDisposable RestoreRow(
        IServiceProvider services,
        OriginHop hop,
        Guid rowId,
        string? rowType,
        string? payload,
        UserIdentifierType? userId,
        string? userRoles,
        string? userPermissions,
        string? tenantId,
        string? correlationId,
        string authenticationType)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (services.GetService<OriginSigner>() is { } signer
            && signer.Verify(
                OriginEnvelope.ForRow(hop, rowId, rowType, payload, userId, userRoles, userPermissions, tenantId, correlationId),
                OriginClaims.Parse(userPermissions).Signature) == OriginVerdict.Rejected)
        {
            return Restore(services, null, null, null, null, correlationId, authenticationType);
        }

        return Restore(services, userId, userRoles, userPermissions, tenantId, correlationId, authenticationType);
    }

    /// <summary>
    /// Sets the captured tenant on the scope. A scope that already resolved a DIFFERENT tenant cannot
    /// take it (a tenant cannot change within a scope, see <see cref="ITenantContext"/>), and running
    /// the captured user's work under another tenant's filter is never right, so that case throws
    /// rather than going on silently: the hop fails the row or message, which is retried and then
    /// dead-lettered where an operator sees it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scope already resolved a different tenant.</exception>
    private static void RestoreTenant(IServiceProvider services, string? tenantId)
    {
        if (tenantId is not { Length: > 0 } tenant
            || services.GetService<ITenantContext>() is not { } tenantContext)
        {
            return;
        }

        if (tenantContext.IsResolved && !string.Equals(tenantContext.TenantId, tenant, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The captured tenant '{tenant}' does not match the tenant '{tenantContext.TenantId}' this scope " +
                "already resolved. A restored hop must open a scope for the captured tenant; it is never run " +
                "under another tenant's query filter.");
        }

        tenantContext.SetTenant(tenant);
    }

    /// <summary>Sets, or clears when nothing was captured, the principal the scope acts as.</summary>
    private static void RestorePrincipal(IServiceProvider services, ClaimsPrincipal? principal)
    {
        if (services.GetService<ScopedUserOverride>() is not { } userOverride)
        {
            return;
        }

        if (principal is null)
        {
            userOverride.Clear();
        }
        else
        {
            userOverride.Set(principal);
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    /// Publishes the origin of the scope that saved while an in-process dispatch runs its events'
    /// handlers, so a scope a handler opens has the saver's tenant and correlation id. A saver with
    /// no tenant publishes none, whatever encloses the dispatch.
    /// </summary>
    /// <remarks>
    /// The user is published only inside a background hop. Outside one, a handler's scope reads through
    /// to the HTTP principal, because a rebuilt copy would lose <c>mfa</c> and the app's own claims. A
    /// dispatch nested in such a dispatch is outside a hop too, so the origin records its kind.
    /// </remarks>
    /// <param name="saver">What the saving scope's context captured.</param>
    /// <returns>A handle that puts back the previously published origin; dispose it when the handlers are done.</returns>
    internal static IDisposable PublishSaver(OutboxOrigin saver)
    {
        var previous = CurrentOrigin.Value;
        CurrentOrigin.Value = previous is { IsOutsideAHop: false } hop
            ? new OriginSnapshot(saver.UserId, saver.UserRoles, saver.UserPermissions, saver.TenantId, saver.CorrelationId, hop.AuthenticationType)
            : new OriginSnapshot(UserId: null, UserRoles: null, UserPermissions: null, saver.TenantId, saver.CorrelationId, "InProcessDispatch", IsOutsideAHop: true);
        return new RestoreHandle(previous);
    }

    /// <summary>
    /// Withdraws the published origin until the returned handle is disposed, so carriers first
    /// resolved meanwhile do not inherit it: where an EXPLICIT choice must win over it
    /// (<c>TenantDataSourceTargets.CreateTenantScope</c>), and around a process-wide cache's load.
    /// </summary>
    /// <returns>A handle that puts the withdrawn origin back.</returns>
    internal static IDisposable Suppress()
    {
        var previous = CurrentOrigin.Value;
        CurrentOrigin.Value = null;
        return new RestoreHandle(previous);
    }

    /// <summary>Puts back the origin that was published before this handle's change.</summary>
    /// <param name="previous">The origin to put back, or null.</param>
    private sealed class RestoreHandle(OriginSnapshot? previous) : IDisposable
    {
        public void Dispose() => CurrentOrigin.Value = previous;
    }
}
