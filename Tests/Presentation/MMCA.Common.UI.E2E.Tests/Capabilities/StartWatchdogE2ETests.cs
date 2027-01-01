using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;

namespace MMCA.Common.UI.E2E.Tests.Capabilities;

/// <summary>
/// Store run 7 D7: the shipped <c>start-watchdog.js</c>, over a host page shaped like a MAUI head's
/// <c>index.html</c>. A start that never replaces the loading placeholder is loaded once more, never twice,
/// and a start that renders in time is left alone.
/// </summary>
public sealed class StartWatchdogE2ETests : GalleryAxeTestBase
{
    private const string HostUrl = "/stuck-start";

    public StartWatchdogE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Fact]
    public async Task AStartThatNeverRenders_IsLoadedOnceMore_AndNotAgain()
    {
        var loads = await ServeHostPageAsync(startsOnLoad: null);

        await Page.GotoAsync(HostUrl);
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        Assert.Equal(2, loads());
    }

    [Fact]
    public async Task AStartThatRendersAfterTheReload_ArmsTheWatchdogAgain()
    {
        var loads = await ServeHostPageAsync(startsOnLoad: 2);

        await Page.GotoAsync(HostUrl);
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        Assert.Equal(2, loads());
        Assert.Null(await Page.EvaluateAsync<string?>("() => sessionStorage.getItem('mmca.start-watchdog')"));
    }

    [Fact]
    public async Task AStartThatRendersInTime_IsNotReloaded()
    {
        var loads = await ServeHostPageAsync(startsOnLoad: 1);

        await Page.GotoAsync(HostUrl);
        await Task.Delay(1000, TestContext.Current.CancellationToken);

        Assert.Equal(1, loads());

        // Loaded with the page, because the back script has to see the touch that starts a swipe.
        Assert.True(await Page.EvaluateAsync<bool>(
            "() => performance.getEntriesByType('resource').some(r => r.name.endsWith('/_content/MMCA.Common.UI/nav-interop.js'))"));
    }

    /// <summary>Serves the host page, counting its loads; the given load (and later ones) render the app.</summary>
    private async Task<Func<int>> ServeHostPageAsync(int? startsOnLoad)
    {
        var count = 0;
        await Page.RouteAsync("**" + HostUrl, route =>
        {
            var load = Interlocked.Increment(ref count);
            var start = load >= startsOnLoad
                ? "<script>setTimeout(() => { document.getElementById('app').innerHTML = '<main>started</main>'; }, 50);</script>"
                : string.Empty;
            return route.FulfillAsync(new RouteFulfillOptions
            {
                ContentType = "text/html",
                Body = "<!DOCTYPE html><html><body><div id=\"app\"><div class=\"host-loading-spinner\"></div></div>"
                    + "<script src=\"/_content/MMCA.Common.UI/start-watchdog.js\" data-wait-ms=\"300\"></script>"
                    + start + "</body></html>",
            });
        });
        return () => Volatile.Read(ref count);
    }
}
