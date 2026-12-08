using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace MMCA.Common.UI.Services.Capabilities.Navigation;

/// <summary>
/// Tells the open page that a deep link landed on it with only a new fragment (U-48). A
/// fragment-only navigation is an anchor jump to the MAUI WebView (blazor.webview.js raises no
/// <see cref="NavigationManager.LocationChanged"/> for it), so a page that reads its emailed link from
/// the fragment would never see a second link opened while it is showing. The
/// <c>DeepLinkListener</c> raises <see cref="SameRouteNavigated"/> after such a navigation, and the
/// auth pages run it through the same handler as a location change.
/// </summary>
/// <remarks>
/// Scoped: one per circuit or WebView, like the pages that subscribe. A head whose navigation does
/// raise the location change (Server, WebAssembly, a test renderer) sees both, so a subscriber must
/// be idempotent for one link; the auth pages are, because reading the fragment consumes it.
/// </remarks>
public sealed class SameRouteDeepLinkNotifier
{
    /// <summary>
    /// Raised after a deep link navigated to the page already showing with only a new fragment.
    /// The arguments carry the absolute target location, as a location change would.
    /// </summary>
    public event EventHandler<LocationChangedEventArgs>? SameRouteNavigated;

    /// <summary>
    /// Whether navigating from <paramref name="current"/> to <paramref name="target"/> changes only
    /// the fragment: same scheme, host, port, path and query, and a different fragment.
    /// </summary>
    /// <param name="current">The location before the navigation.</param>
    /// <param name="target">The absolute target location.</param>
    /// <returns><see langword="true"/> for a fragment-only change.</returns>
    public static bool IsFragmentOnlyChange(Uri current, Uri target)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(target);

        const UriComponents document = UriComponents.SchemeAndServer | UriComponents.Path | UriComponents.Query;
        return Uri.Compare(current, target, document, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0
            && !string.Equals(current.Fragment, target.Fragment, StringComparison.Ordinal);
    }

    /// <summary>Raises <see cref="SameRouteNavigated"/> for an absolute target location.</summary>
    /// <param name="absoluteLocation">The absolute location the deep link navigated to.</param>
    public void Notify(string absoluteLocation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absoluteLocation);
        SameRouteNavigated?.Invoke(this, new LocationChangedEventArgs(absoluteLocation, isNavigationIntercepted: false));
    }
}
