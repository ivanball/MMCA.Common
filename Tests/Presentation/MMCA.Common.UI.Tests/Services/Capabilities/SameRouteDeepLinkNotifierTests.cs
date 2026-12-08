using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Routing;
using MMCA.Common.UI.Services.Capabilities.Navigation;

namespace MMCA.Common.UI.Tests.Services.Capabilities;

/// <summary>
/// The same-route deep-link signal (D1, U-48): which navigations are fragment-only, and the event the
/// open page subscribes to.
/// </summary>
public sealed class SameRouteDeepLinkNotifierTests
{
    [Theory]
    [InlineData("https://app.test/auth/sign-in-link#token=A", "https://app.test/auth/sign-in-link#token=B", true)]
    [InlineData("https://app.test/auth/sign-in-link", "https://app.test/auth/sign-in-link#token=B", true)]
    [InlineData("https://app.test/auth/sign-in-link?x=1#token=A", "https://app.test/auth/sign-in-link?x=1#token=B", true)]
    [InlineData("https://app.test/auth/sign-in-link#token=A", "https://app.test/auth/sign-in-link#token=A", false)]
    [InlineData("https://app.test/auth/sign-in-link", "https://app.test/auth/sign-in-link", false)]
    [InlineData("https://app.test/auth/sign-in-link#token=A", "https://app.test/confirm-email#token=B", false)]
    [InlineData("https://app.test/auth/sign-in-link?x=1#token=A", "https://app.test/auth/sign-in-link?x=2#token=B", false)]
    [InlineData("https://app.test/auth/sign-in-link#token=A", "https://other.test/auth/sign-in-link#token=B", false)]
    [InlineData("https://app.test/auth/sign-in-link#token=A", "https://app.test:8443/auth/sign-in-link#token=B", false)]
    [InlineData("https://app.test/auth/sign-in-link#token=A", "http://app.test/auth/sign-in-link#token=B", false)]
    public void IsFragmentOnlyChange(string current, string target, bool expected) =>
        SameRouteDeepLinkNotifier.IsFragmentOnlyChange(new Uri(current), new Uri(target)).Should().Be(expected);

    [Fact]
    public void IsFragmentOnlyChange_RejectsNull()
    {
        var uri = new Uri("https://app.test/");

        ((Action)(() => SameRouteDeepLinkNotifier.IsFragmentOnlyChange(null!, uri))).Should().Throw<ArgumentNullException>();
        ((Action)(() => SameRouteDeepLinkNotifier.IsFragmentOnlyChange(uri, null!))).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Notify_RaisesTheEventWithTheLocation()
    {
        var notifier = new SameRouteDeepLinkNotifier();
        var raised = new List<LocationChangedEventArgs>();
        notifier.SameRouteNavigated += (_, e) => raised.Add(e);

        notifier.Notify("https://app.test/auth/sign-in-link#token=B");

        raised.Should().ContainSingle();
        raised[0].Location.Should().Be("https://app.test/auth/sign-in-link#token=B");
        raised[0].IsNavigationIntercepted.Should().BeFalse();
    }

    [Fact]
    public void Notify_WithNoSubscriber_DoesNotThrow()
    {
        var act = () => new SameRouteDeepLinkNotifier().Notify("https://app.test/auth/sign-in-link#token=B");

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Notify_RejectsABlankLocation(string location)
    {
        var act = () => new SameRouteDeepLinkNotifier().Notify(location);

        act.Should().Throw<ArgumentException>();
    }
}
