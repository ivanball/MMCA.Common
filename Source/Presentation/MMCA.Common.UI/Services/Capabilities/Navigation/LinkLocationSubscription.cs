using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.UI.Services.Capabilities.Navigation;

/// <summary>
/// Subscribes a link page (sign-in link, email confirmation, password reset) to every navigation that
/// can bring it a new link while it is showing: the <see cref="NavigationManager"/>'s location changes
/// and, on a native head, the same-route deep links the MAUI WebView raises no location change for
/// (<see cref="SameRouteDeepLinkNotifier"/>, Run 22 D1). Disposing unsubscribes from both.
/// </summary>
internal sealed class LinkLocationSubscription : IDisposable
{
    private readonly NavigationManager _navigation;
    private readonly SameRouteDeepLinkNotifier? _sameRoute;
    private readonly EventHandler<LocationChangedEventArgs> _handler;
    private bool _disposed;

    /// <summary>Subscribes <paramref name="handler"/> to both sources.</summary>
    /// <param name="navigation">The page's navigation manager.</param>
    /// <param name="services">The page's service provider; the notifier is optional (a host without
    /// the capabilities registrations has none).</param>
    /// <param name="handler">The page's location-changed handler.</param>
    public LinkLocationSubscription(
        NavigationManager navigation,
        IServiceProvider services,
        EventHandler<LocationChangedEventArgs> handler)
    {
        _navigation = navigation;
        _handler = handler;
        _sameRoute = services.GetService<SameRouteDeepLinkNotifier>();
        _navigation.LocationChanged += handler;
        _sameRoute?.SameRouteNavigated += handler;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _navigation.LocationChanged -= _handler;
        _sameRoute?.SameRouteNavigated -= _handler;
    }
}
