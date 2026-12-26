using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;

namespace MMCA.Common.UI.E2E.Tests.Administration;

/// <summary>
/// The shipped <c>mmcaViewAs</c> script in a real browser: starting and ending a view reloads the app in
/// the same tab, so the list pages' saved search and filters must not cross from the staff user to the
/// viewed account or back.
/// </summary>
public sealed class ViewAsListStateE2ETests : GalleryAxeTestBase
{
    // Loads the script, stores one list state and one unrelated key, answers the script's request with
    // the given status, runs the call, and returns that request's method with the keys left before the
    // reload. The answer is faked in the page: a request that passes through the service worker does not
    // reach a Playwright route on WebKit.
    private const string KeysLeftAfter =
        "async ({ end, status }) => { "
        + "await new Promise((ok, no) => { const s = document.createElement('script'); s.src = '/_content/MMCA.Common.UI/mmca-auth-cookie.js'; s.onload = ok; s.onerror = no; document.head.append(s); }); "
        + "sessionStorage.clear(); "
        + "sessionStorage.setItem('mmca.lps:/users', '{\"filters\":{\"search\":\"private\"}}'); "
        + "sessionStorage.setItem('unrelated', 'kept'); "
        + "const sent = []; window.fetch = async (url, options) => { sent.push(options.method + ' ' + url); return new Response(null, { status }); }; "
        + "if (end) { await window.mmcaViewAs.end('/view-as-probe'); } else { await window.mmcaViewAs.start('/view-as-probe', 'support ticket'); } "
        + "return [...sent, ...Object.keys(sessionStorage).filter(k => k === 'unrelated' || k.startsWith('mmca.lps:')).sort()]; }";

    public ViewAsListStateE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Theory]
    [InlineData(false, 204, false)]
    [InlineData(true, 204, false)]
    [InlineData(true, 500, false)]
    [InlineData(false, 403, true)]
    public async Task AViewThatStartsOrEnds_ForgetsTheListState_AndARefusedStartKeepsIt(bool end, int status, bool kept)
    {
        await Page.GotoAndWaitForBlazorAsync("/login");

        var keys = await Page.EvaluateAsync<string[]>(KeysLeftAfter, new { end, status });

        string[] expected = kept ? ["POST /view-as-probe", "mmca.lps:/users", "unrelated"] : ["POST /view-as-probe", "unrelated"];
        Assert.Equal(expected, keys);
    }
}
