using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;

namespace MMCA.Common.UI.E2E.Tests.Layout.Content;

/// <summary>
/// A full-bleed page starts at the top of the content area, and below a banner the layout shows above
/// it. The upward margin that closes the content area's top padding used to apply in both cases, so
/// the page covered the lower 17.6px of the offline banner (Store manual test run 7).
/// </summary>
public sealed class FullBleedE2ETests : GalleryAxeTestBase
{
    // The page's top edge relative to the content area's, or to the banner's bottom edge.
    private const string GapAbove =
        "() => { const page = document.querySelector('.mmca-full-bleed').getBoundingClientRect(); "
        + "const banner = document.querySelector('#probe-banner'); "
        + "return page.top - (banner ? banner.getBoundingClientRect().bottom : document.querySelector('#main-content').getBoundingClientRect().top); }";

    public FullBleedE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Theory]
    [InlineData(390)]
    [InlineData(1132)]
    public async Task FullBleedPage_StartsAtTheTop_AndNeverCoversABanner(int width)
    {
        await Page.SetViewportSizeAsync(width, 800);
        await Page.GotoAndWaitForBlazorAsync("/full-bleed");

        Assert.InRange(await Page.EvaluateAsync<double>(GapAbove), -0.5, 0.5);

        // The gallery is always online, so stand in for the banner with an element in its place.
        await Page.EvaluateAsync(
            "() => { const banner = document.createElement('div'); banner.id = 'probe-banner'; banner.textContent = 'You are offline'; document.querySelector('#main-content').prepend(banner); }");

        Assert.InRange(await Page.EvaluateAsync<double>(GapAbove), -0.5, 0.5);
    }
}
