using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;

namespace MMCA.Common.UI.E2E.Tests.Capabilities;

/// <summary>
/// The shipped <c>capabilities-interop.js</c> <c>shareLink</c> export in a real browser (G26-4), with
/// <c>navigator.share</c> stubbed per case: a dismissed share sheet (AbortError) still reports that a
/// share UI was presented, so <c>SharePageButton</c> does not copy the link and toast right after the
/// user cancelled, while a refused share (NotAllowedError) and a browser without the Web Share API
/// report false, which is what sends the caller to copy-link.
/// </summary>
public sealed class ShareInteropE2ETests : GalleryAxeTestBase
{
    private const string ShareLinkWith =
        "async (outcome) => { "
        + "const capabilities = await import('/_content/MMCA.Common.UI/capabilities-interop.js'); "
        + "const stub = outcome === 'absent' ? undefined "
        + ": () => outcome === 'shared' ? Promise.resolve() : Promise.reject(new DOMException('stubbed', outcome)); "
        + "Object.defineProperty(navigator, 'share', { value: stub, configurable: true, writable: true }); "
        + "return await capabilities.shareLink('Talk', 'https://example.com/talk'); }";

    public ShareInteropE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Theory]
    [InlineData("shared", true)]
    [InlineData("AbortError", true)]
    [InlineData("NotAllowedError", false)]
    [InlineData("absent", false)]
    public async Task ShareLink_ReportsWhetherAShareUiWasPresented(string outcome, bool expected)
    {
        await Page.GotoAndWaitForBlazorAsync("/login");

        var presented = await Page.EvaluateAsync<bool>(ShareLinkWith, outcome);

        Assert.Equal(expected, presented);
    }
}
