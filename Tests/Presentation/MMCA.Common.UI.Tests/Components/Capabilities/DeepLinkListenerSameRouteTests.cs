using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Components.Capabilities;
using MMCA.Common.UI.Services.Capabilities.Navigation;

namespace MMCA.Common.UI.Tests.Components.Capabilities;

/// <summary>
/// D1 (U-48): a deep link to the page already showing with only a new fragment is an anchor jump to
/// the MAUI WebView, which raises no <see cref="NavigationManager.LocationChanged"/>. bUnit's
/// navigation manager does raise it, which is why the defect escaped, so these cases use a navigation
/// manager that, like the WebView, stays silent on a fragment-only navigation, and assert the
/// <see cref="DeepLinkListener"/> raises <see cref="SameRouteDeepLinkNotifier.SameRouteNavigated"/>
/// in its place.
/// </summary>
public sealed class DeepLinkListenerSameRouteTests : BunitTestBase
{
    private const string Base = "http://localhost/";

    private const string LinkA = "/auth/sign-in-link#email=ada%40example.com&token=A";

    private const string LinkB = "/auth/sign-in-link#email=ada%40example.com&token=B";

    [Fact]
    public void LiveFragmentOnlyLink_RaisesTheNotifierWithTheAbsoluteTarget()
    {
        var (dispatcher, navigation, raised) = Arrange(LinkA);
        var cut = RenderUnderTest<DeepLinkListener>(_ => { });

        dispatcher.Publish(LinkB);

        cut.WaitForAssertion(() => raised.Should().ContainSingle().Which.Should().Be(Base + LinkB.TrimStart('/')));
        navigation.Uri.Should().Be(Base + LinkB.TrimStart('/'));
        navigation.LocationChangedCount.Should().Be(0, "the fake mirrors the WebView: no location change for an anchor jump");
    }

    [Fact]
    public void ColdStartFragmentOnlyLink_RaisesTheNotifier()
    {
        var (dispatcher, _, raised) = Arrange(LinkA);
        dispatcher.Publish(LinkB);

        RenderUnderTest<DeepLinkListener>(_ => { });

        raised.Should().ContainSingle().Which.Should().Be(Base + LinkB.TrimStart('/'));
    }

    [Fact]
    public void ALinkToAnotherPath_DoesNotRaiseTheNotifier()
    {
        var (dispatcher, navigation, raised) = Arrange(LinkA);
        var cut = RenderUnderTest<DeepLinkListener>(_ => { });

        dispatcher.Publish("/confirm-email#email=ada%40example.com&token=B");

        cut.WaitForAssertion(() => navigation.Uri.Should().EndWith("/confirm-email#email=ada%40example.com&token=B"));
        raised.Should().BeEmpty("a path change raises its own location change");
    }

    [Fact]
    public void TheSameLinkAgain_DoesNotRaiseTheNotifier()
    {
        var (dispatcher, navigation, raised) = Arrange(LinkA);
        var cut = RenderUnderTest<DeepLinkListener>(_ => { });

        dispatcher.Publish(LinkA);

        cut.WaitForAssertion(() => navigation.NavigateCount.Should().Be(1));
        raised.Should().BeEmpty("the fragment did not change");
    }

    [Fact]
    public void WithoutTheNotifierRegistered_AFragmentOnlyLinkStillNavigates()
    {
        var dispatcher = new DeepLinkDispatcher();
        Services.AddSingleton<IDeepLinkDispatcher>(dispatcher);
        var navigation = new WebViewLikeNavigationManager(Base + LinkA.TrimStart('/'));
        Services.AddSingleton<NavigationManager>(navigation);
        var cut = RenderUnderTest<DeepLinkListener>(_ => { });

        dispatcher.Publish(LinkB);

        cut.WaitForAssertion(() => navigation.Uri.Should().Be(Base + LinkB.TrimStart('/')));
    }

    private (DeepLinkDispatcher Dispatcher, WebViewLikeNavigationManager Navigation, List<string> Raised) Arrange(string currentRoute)
    {
        var dispatcher = new DeepLinkDispatcher();
        Services.AddSingleton<IDeepLinkDispatcher>(dispatcher);

        var navigation = new WebViewLikeNavigationManager(Base + currentRoute.TrimStart('/'));
        Services.AddSingleton<NavigationManager>(navigation);

        var notifier = new SameRouteDeepLinkNotifier();
        Services.AddSingleton(notifier);
        var raised = new List<string>();
        notifier.SameRouteNavigated += (_, e) =>
        {
            lock (raised)
            {
                raised.Add(e.Location);
            }
        };

        return (dispatcher, navigation, raised);
    }

    /// <summary>
    /// Mirrors blazor.webview.js: a navigation that changes only the fragment moves the URI and raises
    /// no location change; any other navigation raises one.
    /// </summary>
    private sealed class WebViewLikeNavigationManager : NavigationManager
    {
        public WebViewLikeNavigationManager(string uri) => Initialize(Base, uri);

        public int LocationChangedCount { get; private set; }

        public int NavigateCount { get; private set; }

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            NavigateCount++;
            var current = new Uri(Uri);
            var target = ToAbsoluteUri(uri);
            Uri = target.ToString();

            if (!SameRouteDeepLinkNotifier.IsFragmentOnlyChange(current, target) && current != target)
            {
                LocationChangedCount++;
                NotifyLocationChanged(isInterceptedLink: false);
            }
        }
    }
}
