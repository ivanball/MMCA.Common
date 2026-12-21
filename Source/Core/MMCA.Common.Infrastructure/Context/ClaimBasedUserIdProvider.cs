using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Infrastructure.Context;

/// <summary>
/// Extracts the user identifier from the connection's <c>sub</c> claim (or the
/// <see cref="System.Security.Claims.ClaimTypes.NameIdentifier"/> form the bearer handler maps it to)
/// so that <see cref="IHubContext{THub}"/>.Clients.User(userId) routes to the correct connections.
/// </summary>
/// <param name="tenancy">
/// The host's tenancy settings. With <c>Tenancy:Enabled</c> and a tenant claim on the principal the
/// identifier is qualified by the tenant, so user N of one tenant and user N of another are two
/// addresses; otherwise it is the bare user id, as on a single-tenant host.
/// </param>
public sealed class ClaimBasedUserIdProvider(IOptions<TenancySettings>? tenancy = null) : IUserIdProvider
{
    /// <inheritdoc />
    public string? GetUserId(HubConnectionContext connection) =>
        connection?.User.FindUserIdValue() is { } userId
            ? TenantDeliveryAddress.User(TenantDeliveryAddress.TenantOf(connection.User, tenancy?.Value), userId)
            : null;
}
