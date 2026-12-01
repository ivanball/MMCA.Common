using System.Security.Claims;

namespace MMCA.Common.Application.Interfaces.Infrastructure.Notifications;

/// <summary>
/// Decides whether a caller may subscribe to a live channel.
/// <para>
/// SECURITY: the notification hub validates only the SHAPE of a channel key, which is not
/// entitlement: a well-formed key says nothing about whether the caller may receive what is
/// published to it (live poll results, session-scoped announcements). A host that uses channels
/// MUST register an implementation of this interface; with none registered the hub refuses every
/// channel join (fail closed) and logs a warning.
/// </para>
/// </summary>
public interface IChannelJoinAuthorizer
{
    /// <summary>
    /// Whether <paramref name="user"/> may join <paramref name="channelKey"/>. The key has already
    /// passed the configured shape pattern.
    /// </summary>
    /// <param name="user">The connection's principal (authenticated: the hub requires it).</param>
    /// <param name="channelKey">The channel the caller asked to join, e.g. <c>event:42</c>.</param>
    /// <param name="cancellationToken">The connection's cancellation token.</param>
    /// <returns><see langword="true"/> to admit the connection to the channel.</returns>
    ValueTask<bool> CanJoinAsync(
        ClaimsPrincipal? user,
        string channelKey,
        CancellationToken cancellationToken = default);
}
