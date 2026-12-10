using System.Text.Json;
using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;

namespace MMCA.Common.UI.E2E.Tests.Capabilities;

/// <summary>
/// The shipped <c>nav-interop.js</c> <c>tryGoBack</c> export in a real browser. The MAUI host closes
/// the app when it answers <c>atRoot</c>, so it must answer that at the first history entry even when a
/// FORWARD entry keeps <c>history.length</c> above 1: after a deep-link cold start the landing entry is
/// followed by the link's entry, and Back used to loop on the landing page (ADC Run 23 A-75).
/// </summary>
public sealed class BackNavigationInteropE2ETests : GalleryAxeTestBase
{
    // Pushes one entry, optionally goes back to the first one (leaving the pushed one as a forward
    // entry), then reports the history length and what tryGoBack answered.
    private const string TryGoBackAfter =
        "async (returnToFirst) => { "
        + "const nav = await import('/_content/MMCA.Common.UI/nav-interop.js'); "
        + "const popped = () => new Promise(r => window.addEventListener('popstate', r, { once: true })); "
        + "history.pushState(null, '', location.pathname + '#second'); "
        + "if (returnToFirst) { const p = popped(); history.back(); await p; } "
        + "const length = history.length; "
        + "const result = await nav.tryGoBack(); "
        + "return { length, handled: result.handled, atRoot: result.atRoot, hash: location.hash }; }";

    public BackNavigationInteropE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Fact]
    public async Task TryGoBack_AtTheFirstEntryWithAForwardEntry_IsAtRoot()
    {
        var window = await OpenFirstEntryWindowAsync();

        var outcome = await window.EvaluateAsync<JsonElement>(TryGoBackAfter, true);

        Assert.Equal(2, outcome.GetProperty("length").GetInt32());
        Assert.False(outcome.GetProperty("handled").GetBoolean());
        Assert.True(outcome.GetProperty("atRoot").GetBoolean());
    }

    [Fact]
    public async Task TryGoBack_WithAPreviousEntry_GoesBack()
    {
        var window = await OpenFirstEntryWindowAsync();

        var outcome = await window.EvaluateAsync<JsonElement>(TryGoBackAfter, false);

        Assert.True(outcome.GetProperty("handled").GetBoolean());
        Assert.False(outcome.GetProperty("atRoot").GetBoolean());
        Assert.Equal(string.Empty, outcome.GetProperty("hash").GetString());
    }

    /// <summary>
    /// A window whose FIRST history entry is the gallery page, as in the app's WebView. The test page
    /// itself keeps Playwright's initial about:blank entry behind it, so going back from its first
    /// gallery entry would leave the document.
    /// </summary>
    private async Task<IPage> OpenFirstEntryWindowAsync()
    {
        await Page.GotoAndWaitForBlazorAsync("/login");
        var window = await Page.RunAndWaitForPopupAsync(() => Page.EvaluateAsync("() => { window.open('/login'); }"));
        await window.WaitForBlazorAsync();
        return window;
    }
}
