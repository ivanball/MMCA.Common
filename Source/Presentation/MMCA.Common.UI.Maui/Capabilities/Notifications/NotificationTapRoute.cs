using Microsoft.Extensions.Logging;
using MMCA.Common.UI.Services.Capabilities.Navigation;

namespace MMCA.Common.UI.Maui.Capabilities.Notifications;

/// <summary>
/// The shape rule for the route a local notification carries to its tap (ADR-042, ADR-043). The route
/// is checked twice: when the notification is scheduled (<see cref="EnsureSchedulable"/>), so a caller
/// bug fails where it was written, and when the tap arrives (<see cref="TryPublish"/>), so a route that
/// is not safe to publish is dropped instead of thrown out of the platform's tap callback, where an
/// escape reaches the process-wide unhandled-error handler.
/// <para>
/// Both checks are <see cref="DeepLinkDispatcher.TryComposeRoute"/>, the rule every other native entry
/// point applies: an app-relative path (<see cref="DeepLinkDispatcher.IsAppRelativeRoute"/>) whose
/// percent-decoded path is also safe for the router.
/// </para>
/// <para>
/// Uses no MAUI API, so the test project compiles this file as source.
/// </para>
/// </summary>
internal static partial class NotificationTapRoute
{
    /// <summary>
    /// Throws when <paramref name="route"/> is present but could never be published on tap.
    /// </summary>
    /// <param name="route">The request's deep-link route; <see langword="null"/> or empty means none.</param>
    /// <exception cref="ArgumentException">The route is not an app-relative route that is safe to publish.</exception>
    public static void EnsureSchedulable(string? route)
    {
        if (!string.IsNullOrEmpty(route) && !IsPublishable(route))
        {
            throw new ArgumentException(
                "A notification's deep-link route must be an app-relative path beginning with a single '/', with no scheme, backslash or control character.",
                nameof(route));
        }
    }

    /// <summary>
    /// Publishes the route a tapped notification returned, or drops it (and logs the drop) when it is
    /// not safe to publish. Never throws for a bad route.
    /// </summary>
    /// <param name="dispatcher">The deep-link dispatcher the shared listener drains.</param>
    /// <param name="route">The tapped notification's returning data.</param>
    /// <param name="logger">Receives one line per dropped route; the route itself is not logged.</param>
    /// <returns>Whether the route was published.</returns>
    public static bool TryPublish(IDeepLinkDispatcher dispatcher, string? route, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(logger);

        if (string.IsNullOrWhiteSpace(route))
        {
            return false;
        }

        if (!IsPublishable(route))
        {
            LogDroppedRoute(logger, route.Length);
            return false;
        }

        dispatcher.Publish(route);
        return true;
    }

    /// <summary>
    /// Splits the route into its still-encoded path, query and fragment and applies
    /// <see cref="DeepLinkDispatcher.TryComposeRoute"/> to the parts.
    /// </summary>
    private static bool IsPublishable(string route)
    {
        var fragmentStart = route.IndexOf('#', StringComparison.Ordinal);
        var beforeFragment = fragmentStart < 0 ? route : route[..fragmentStart];
        var fragment = fragmentStart < 0 ? null : route[(fragmentStart + 1)..];

        var queryStart = beforeFragment.IndexOf('?', StringComparison.Ordinal);
        var path = queryStart < 0 ? beforeFragment : beforeFragment[..queryStart];
        var query = queryStart < 0 ? null : beforeFragment[(queryStart + 1)..];

        return DeepLinkDispatcher.TryComposeRoute(path, query, fragment, out _);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped a notification tap whose route ({RouteLength} characters) is not an app-relative route")]
    private static partial void LogDroppedRoute(ILogger logger, int routeLength);
}
