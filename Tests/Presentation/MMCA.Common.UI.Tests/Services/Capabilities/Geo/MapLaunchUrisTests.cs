using AwesomeAssertions;
using MMCA.Common.UI.Services.Capabilities.Geo;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Geo;

/// <summary>
/// G26-10: the label <see cref="IMapNavigationService.OpenAddressAsync"/> receives reaches the maps
/// target wherever the target supports one, and a blank or redundant label leaves the address-only
/// URI unchanged. The MAUI head's device behavior is checked on a phone; these pin the URIs it opens.
/// </summary>
public sealed class MapLaunchUrisTests
{
    private const string Address = "1 Main St, Atlanta";

    [Fact]
    public void ForBrowser_SearchesTheLabelWithTheAddress() =>
        MapLaunchUris.ForBrowser(Address, "Georgia Tech Hotel").AbsoluteUri
            .Should().Be("https://www.google.com/maps/search/?api=1&query=Georgia%20Tech%20Hotel%2C%201%20Main%20St%2C%20Atlanta");

    [Fact]
    public void ForAndroid_PutsTheLabelInParentheses() =>
        MapLaunchUris.ForAndroid(Address, "Georgia Tech Hotel").OriginalString
            .Should().Be("geo:0,0?q=1%20Main%20St%2C%20Atlanta%20%28Georgia%20Tech%20Hotel%29");

    [Fact]
    public void ForApple_GivesTheAddressExplicitlyAndTheLabelAsTheQuery() =>
        MapLaunchUris.ForApple(Address, "Georgia Tech Hotel").AbsoluteUri
            .Should().Be("https://maps.apple.com/?address=1%20Main%20St%2C%20Atlanta&q=Georgia%20Tech%20Hotel");

    [Fact]
    public void ForWindows_IsTheAddressSearch() =>
        MapLaunchUris.ForWindows(Address).OriginalString
            .Should().Be("bingmaps:?q=1%20Main%20St%2C%20Atlanta");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("main st")]
    public void ABlankOrRedundantLabel_LeavesTheAddressOnlyUris(string? label)
    {
        MapLaunchUris.ForBrowser(Address, label).AbsoluteUri
            .Should().Be("https://www.google.com/maps/search/?api=1&query=1%20Main%20St%2C%20Atlanta");
        MapLaunchUris.ForAndroid(Address, label).OriginalString
            .Should().Be("geo:0,0?q=1%20Main%20St%2C%20Atlanta");
        MapLaunchUris.ForApple(Address, label).AbsoluteUri
            .Should().Be("https://maps.apple.com/?q=1%20Main%20St%2C%20Atlanta");
    }

    [Fact]
    public void TheLabelIsTrimmedAndEscaped() =>
        MapLaunchUris.ForApple(Address, "  Hall A & B  ").AbsoluteUri
            .Should().EndWith("&q=Hall%20A%20%26%20B");
}
