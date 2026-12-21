using System.Security.Claims;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Tenancy;

namespace MMCA.Common.Infrastructure.Notifications;

/// <summary>
/// The one place that turns a tenant and a user into a live delivery address, so the connection
/// side (<see cref="Context.ClaimBasedUserIdProvider"/>, <see cref="NotificationHub"/>) and the
/// sending side (<see cref="Push.SignalRPushNotificationSender"/>) cannot drift apart. It does for
/// live delivery what <c>TenantCacheKey.Scope</c> does for cache keys.
/// </summary>
/// <remarks>
/// <para>
/// With a database per tenant the user ids repeat, so an address made of the user id alone reaches
/// user N of every tenant. Qualifying it with the tenant keeps a message, and a broadcast, inside
/// the tenant it was sent in.
/// </para>
/// <para>
/// No tenant, the bare address: a host without <c>Tenancy:Enabled</c>, a connection whose token
/// carries no tenant claim and a sending scope with no resolved tenant all behave exactly as a
/// single-tenant host does. The two sides read different sources on purpose. A connection has only
/// its signed principal (SignalR opens a fresh scope per invocation, so no resolved tenant survives
/// there); a sender has only the tenant resolved in the scope it runs in.
/// </para>
/// </remarks>
internal static class TenantDeliveryAddress
{
    /// <summary>
    /// The prefix of every tenant group name. Reserved: the hub refuses a channel join or leave
    /// whose key starts with it, whatever <c>ChannelKeyPattern</c> the host configured, so a client
    /// can never place itself in another tenant's broadcast group.
    /// </summary>
    internal const string TenantGroupPrefix = "mmca.tenant:";

    private const string UserMarker = "t:";

    /// <summary>The tenant a connection belongs to: the tenant claim of its principal.</summary>
    /// <param name="user">The connection's principal.</param>
    /// <param name="tenancy">The host's tenancy settings, or <see langword="null"/> when it has none.</param>
    /// <returns>The tenant id, or <see langword="null"/> when tenancy is off or the claim is absent.</returns>
    internal static string? TenantOf(ClaimsPrincipal? user, TenancySettings? tenancy) =>
        tenancy is { Enabled: true } ? Normalize(user?.FindFirst(tenancy.ClaimType)?.Value) : null;

    /// <summary>The tenant a sender sends in: the tenant resolved in its scope.</summary>
    /// <param name="tenantContext">The sending scope's tenant context.</param>
    /// <param name="tenancy">The host's tenancy settings, or <see langword="null"/> when it has none.</param>
    /// <returns>The tenant id, or <see langword="null"/> when tenancy is off or no tenant is resolved.</returns>
    internal static string? TenantOf(ITenantContext? tenantContext, TenancySettings? tenancy) =>
        tenancy is { Enabled: true } && tenantContext is { IsResolved: true }
            ? Normalize(tenantContext.TenantId)
            : null;

    /// <summary>The user address SignalR routes by: the bare user id, or the id qualified by its tenant.</summary>
    /// <param name="tenantId">The tenant, or <see langword="null"/> for none.</param>
    /// <param name="userId">The user id in its invariant text form.</param>
    /// <returns>The address a connection is identified by and a sender targets.</returns>
    internal static string User(string? tenantId, string userId) =>
        tenantId is null ? userId : string.Concat(UserMarker, tenantId, ":", userId);

    /// <summary>The group every connection of one tenant joins on connect, and a tenant broadcast targets.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <returns>The group name.</returns>
    internal static string Group(string tenantId) => string.Concat(TenantGroupPrefix, tenantId);

    // The same trim the tenant gate applies to a claim (TenantResolutionMiddleware.Resolve), so a
    // claim with stray whitespace addresses the tenant the request was resolved to.
    private static string? Normalize(string? tenantId) =>
        string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim();
}
