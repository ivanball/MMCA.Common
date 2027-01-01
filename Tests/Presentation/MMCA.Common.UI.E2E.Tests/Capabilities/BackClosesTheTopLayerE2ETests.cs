using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace MMCA.Common.UI.E2E.Tests.Capabilities;

/// <summary>
/// Store run 7 D2: Back in the app left the page while a dialog, a date picker, a list, a menu or a drawer
/// was open on it. <c>tryGoBack</c> now closes the top layer first and leaves the page only on the next Back.
/// Every layer here is the real MudBlazor one, because the script finds them by MudBlazor's class names and
/// closes them through MudBlazor's own handlers.
/// </summary>
public sealed class BackClosesTheTopLayerE2ETests : GalleryAxeTestBase
{
    private const string GoBack =
        "async () => { const nav = await import('/_content/MMCA.Common.UI/nav-interop.js'); "
        + "const r = await nav.tryGoBack(); return r.handled + '|' + location.pathname; }";

    public BackClosesTheTopLayerE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Theory]
    [InlineData("dialog", ".mud-dialog")]
    [InlineData("drawer", ".mud-drawer-temporary.mud-drawer--open")]
    [InlineData("list", ".mud-popover-open .mud-list-item")]
    [InlineData("date picker", ".mud-popover-open .mud-picker-calendar-day.mud-selected")]
    [InlineData("menu", ".mud-popover-open .mud-menu-item")]
    public async Task Back_ClosesTheOpenLayer_AndLeavesThePageOnlyTheNextTime(string layer, string openSelector)
    {
        await Page.GotoAndWaitForBlazorAsync("/login");
        await Page.GotoAndWaitForBlazorAsync("/layers");
        await OpenAsync(layer);
        var open = Page.Locator(openSelector).First;
        await Expect(open).ToBeVisibleAsync();

        Assert.Equal("true|/layers", await Page.EvaluateAsync<string>(GoBack));

        await Expect(Page.Locator(openSelector)).ToHaveCountAsync(0);
        await Page.EvaluateAsync("() => { import('/_content/MMCA.Common.UI/nav-interop.js').then(n => n.tryGoBack()); }");
        await Page.WaitForURLAsync("**/login");
    }

    [Fact]
    public async Task Back_WithAListOpenOverADialogsPage_ClosesOneLayerPerPress()
    {
        await Page.GotoAndWaitForBlazorAsync("/login");
        await Page.GotoAndWaitForBlazorAsync("/layers");
        await OpenAsync("drawer");
        await Expect(Page.Locator(".mud-drawer-temporary.mud-drawer--open")).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Open dialog" }).DispatchEventAsync("click");
        await Expect(Page.Locator(".mud-dialog")).ToBeVisibleAsync();

        Assert.Equal("true|/layers", await Page.EvaluateAsync<string>(GoBack));
        await Expect(Page.Locator(".mud-dialog")).ToHaveCountAsync(0);
        await Expect(Page.Locator(".mud-drawer-temporary.mud-drawer--open")).ToBeVisibleAsync();

        Assert.Equal("true|/layers", await Page.EvaluateAsync<string>(GoBack));
        await Expect(Page.Locator(".mud-drawer-temporary.mud-drawer--open")).ToHaveCountAsync(0);
    }

    // ADC run 26 A-75: an edge swipe touches the page before Android takes it over and sends Back. MudBlazor
    // closes a list or a menu on that touch, so Back found nothing open and left the page.
    [Theory]
    [InlineData("list", ".mud-popover-open .mud-list-item")]
    [InlineData("menu", ".mud-popover-open .mud-menu-item")]
    public async Task ABackSwipeWhoseTouchClosedTheLayer_StaysOnThePage_AndTheNextOneLeaves(string layer, string openSelector)
    {
        await OpenLayersAsync();
        await OpenAsync(layer);
        await Expect(Page.Locator(openSelector).First).ToBeVisibleAsync();

        await TouchAsync(x: 2, endsWith: "pointercancel");
        await Expect(Page.Locator(openSelector)).ToHaveCountAsync(0);

        Assert.Equal("true|/layers", await Page.EvaluateAsync<string>(GoBack));
        await TouchAsync(x: 2, endsWith: "pointercancel");
        await Page.EvaluateAsync("() => { import('/_content/MMCA.Common.UI/nav-interop.js').then(n => n.tryGoBack()); }");
        await Page.WaitForURLAsync("**/login");
    }

    // A list closed by a tap, or by the start of a scroll, is done with: the Back after it is a new wish.
    [Theory]
    [InlineData(2, "pointerup")]
    [InlineData(400, "pointercancel")]
    public async Task AListClosedByAnotherTouch_DoesNotHoldTheNextBack(int x, string endsWith)
    {
        await OpenLayersAsync();
        await OpenAsync("list");
        await Expect(Page.Locator(".mud-popover-open .mud-list-item").First).ToBeVisibleAsync();

        await TouchAsync(x, endsWith);
        await Expect(Page.Locator(".mud-popover-open .mud-list-item")).ToHaveCountAsync(0);

        await Page.EvaluateAsync("() => { import('/_content/MMCA.Common.UI/nav-interop.js').then(n => n.tryGoBack()); }");
        await Page.WaitForURLAsync("**/login");
    }

    // The script is loaded at start in an app (start-watchdog.js), so it sees the touch.
    private async Task OpenLayersAsync()
    {
        await Page.GotoAndWaitForBlazorAsync("/login");
        await Page.GotoAndWaitForBlazorAsync("/layers");
        await Page.EvaluateAsync("() => import('/_content/MMCA.Common.UI/nav-interop.js').then(() => true)");
    }

    private Task<bool> TouchAsync(int x, string endsWith) => Page.EvaluateAsync<bool>(
        "([x, endsWith]) => { const y = window.innerHeight - 5; const at = { clientX: x, clientY: y, pointerId: 7, pointerType: 'touch', isPrimary: true, bubbles: true }; "
        + "const on = document.elementFromPoint(x, y) || document.body; "
        + "on.dispatchEvent(new PointerEvent('pointerdown', at)); on.dispatchEvent(new PointerEvent(endsWith, at)); return true; }",
        new object[] { x, endsWith });

    private Task OpenAsync(string layer) => layer switch
    {
        "dialog" => Page.GetByRole(AriaRole.Button, new() { Name = "Open dialog" }).ClickAsync(),
        "drawer" => Page.GetByRole(AriaRole.Button, new() { Name = "Open drawer" }).ClickAsync(),
        "list" => Page.GetByLabel("State").First.ClickAsync(),
        "date picker" => Page.GetByRole(AriaRole.Button, new() { Name = "Open", Exact = true }).ClickAsync(),
        "menu" => Page.GetByRole(AriaRole.Button, new() { Name = "Sample menu" }).ClickAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(layer), layer, "not a layer of the gallery page"),
    };
}
