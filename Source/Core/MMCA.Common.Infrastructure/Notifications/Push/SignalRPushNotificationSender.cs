using System.Globalization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Persistence.Tenancy;

namespace MMCA.Common.Infrastructure.Notifications.Push;

/// <summary>
/// Sends push notifications to connected clients via SignalR. Uses <see cref="IHubContext{THub}"/>
/// to send messages without requiring a direct hub connection. Batches large user lists to avoid
/// overwhelming the SignalR connection manager.
/// </summary>
/// <param name="hubContext">The hub context messages are sent through.</param>
/// <param name="tenantContext">
/// The tenant of the scope this sender was resolved in. With <c>Tenancy:Enabled</c> and a resolved
/// tenant a message for user N reaches only that tenant's user N, and a broadcast only that
/// tenant's connections. Resolve the sender from the scope the work runs in.
/// </param>
/// <param name="tenancy">The host's tenancy settings.</param>
/// <remarks>
/// A scope with no resolved tenant addresses the bare user id and broadcasts to every connection,
/// as a single-tenant host does. On a multi-tenant host that bare address matches no tenant's
/// connection, so a sender with no tenant reaches no tenant's user: it fails closed.
/// </remarks>
public sealed class SignalRPushNotificationSender(
    IHubContext<NotificationHub> hubContext,
    ITenantContext? tenantContext = null,
    IOptions<TenancySettings>? tenancy = null) : IPushNotificationSender
{
    private const int BatchSize = 100;

    /// <inheritdoc />
    public Task SendToUserAsync(UserIdentifierType userId, string title, string body, Dictionary<string, string>? metadata = null, CancellationToken cancellationToken = default) =>
        hubContext.Clients
            .User(TenantDeliveryAddress.User(SendingTenant(), userId.ToString(CultureInfo.InvariantCulture)))
            .SendAsync(NotificationHub.ReceiveNotificationMethod, title, body, metadata, cancellationToken);

    /// <inheritdoc />
    public async Task SendToUsersAsync(IEnumerable<UserIdentifierType> userIds, string title, string body, Dictionary<string, string>? metadata = null, CancellationToken cancellationToken = default)
    {
        foreach (IReadOnlyList<string> batch in BatchUserIds(userIds, SendingTenant()))
        {
            await hubContext.Clients
                .Users(batch)
                .SendAsync(NotificationHub.ReceiveNotificationMethod, title, body, metadata, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task BroadcastAsync(string title, string body, Dictionary<string, string>? metadata = null, CancellationToken cancellationToken = default) =>
        BroadcastTarget()
            .SendAsync(NotificationHub.ReceiveNotificationMethod, title, body, metadata, cancellationToken);

    private static IEnumerable<IReadOnlyList<string>> BatchUserIds(IEnumerable<UserIdentifierType> userIds, string? tenantId)
    {
        var batch = new List<string>(BatchSize);
        foreach (UserIdentifierType userId in userIds)
        {
            batch.Add(TenantDeliveryAddress.User(tenantId, userId.ToString(CultureInfo.InvariantCulture)));
            if (batch.Count >= BatchSize)
            {
                yield return batch;
                batch = [];
            }
        }

        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    private string? SendingTenant() => TenantDeliveryAddress.TenantOf(tenantContext, tenancy?.Value);

    private IClientProxy BroadcastTarget() =>
        SendingTenant() is { } tenantId
            ? hubContext.Clients.Group(TenantDeliveryAddress.Group(tenantId))
            : hubContext.Clients.All;
}
