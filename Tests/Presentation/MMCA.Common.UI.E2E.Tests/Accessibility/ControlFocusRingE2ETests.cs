using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace MMCA.Common.UI.E2E.Tests.Accessibility;

/// <summary>
/// WCAG 2.4.7 and 1.4.11 on the controls whose keyboard focus MudBlazor shows only as a hover tint of
/// about 1.1 to 1.2:1 or not at all: checkbox, switch, radio, star rating, list item, menu item and the
/// pager's "Rows per page" select. Each is reached by keyboard and
/// must show a ring of at least 2px at 3:1 against what surrounds it, in both themes, that no scrolling
/// or clipping ancestor cuts off. A mouse click shows no ring.
/// </summary>
public sealed class ControlFocusRingE2ETests : GalleryAxeTestBase
{
    /// <summary>Upper bound on the tab walk; the page has far fewer controls than this.</summary>
    private const int MaxTabStops = 60;

    /// <summary>Answers what is wrong with the ring of the focused control, or an empty string.</summary>
    private static readonly string DescribeRing = ReadScript();

    public ControlFocusRingE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Theory]
    [InlineData("focus-checkbox", "light")]
    [InlineData("focus-checkbox", "dark")]
    [InlineData("focus-switch", "light")]
    [InlineData("focus-switch", "dark")]
    [InlineData("focus-radio", "light")]
    [InlineData("focus-radio", "dark")]
    [InlineData("focus-rating", "light")]
    [InlineData("focus-rating", "dark")]
    [InlineData("focus-list", "light")]
    [InlineData("focus-list", "dark")]
    public async Task AControlFocusedByKeyboard_ShowsAVisibleRing(string testId, string theme)
    {
        await OpenAsync(theme);
        var control = Page.GetByTestId(testId);

        await TabIntoAsync(control);

        await AssertRingAsync(control, testId);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task ThePagerSelectFocusedByKeyboard_ShowsAVisibleRing(string theme)
    {
        await OpenAsync(theme, "/grid/paged");
        var select = Page.Locator(".mud-table-pagination-select").First;
        await Expect(select).ToBeVisibleAsync();

        await TabIntoAsync(select);

        await AssertRingAsync(select, "rows per page");
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task AMenuItemFocusedByKeyboard_ShowsAVisibleRing(string theme)
    {
        await OpenAsync(theme);
        await TabIntoAsync(Page.GetByTestId("focus-menu"));
        await Page.Keyboard.PressAsync("Enter");
        var menu = Page.Locator(".mud-popover-open .mud-menu-list");

        // MudMenu focuses its first item once open, and the popover fades in; measure it at rest.
        await Expect(menu.Locator(".mud-menu-item").First).ToBeFocusedAsync();
        await Page.WaitForFunctionAsync("() => getComputedStyle(document.querySelector('.mud-popover-open')).opacity === '1'");

        await AssertRingAsync(menu, "menu item");
    }

    [Theory]
    [InlineData("focus-checkbox", "input")]
    [InlineData("focus-switch", "input")]
    [InlineData("focus-radio", "input")]
    [InlineData("focus-rating", ".mud-rating-item")]
    [InlineData("focus-list", ".mud-list-item")]
    public async Task AControlFocusedByMouse_ShowsNoRing(string testId, string target)
    {
        await OpenAsync("light");
        var control = Page.GetByTestId(testId);

        await control.Locator(target).First.ClickAsync();

        var problem = await control.EvaluateAsync<string>(DescribeRing);
        Assert.StartsWith("no outline", problem, StringComparison.Ordinal);
    }

    private static async Task AssertRingAsync(ILocator control, string name)
    {
        var problem = await control.EvaluateAsync<string>(DescribeRing);

        Assert.True(problem.Length == 0, $"{name}: {problem}.");
    }

    private async Task OpenAsync(string theme, string path = "/interaction")
    {
        await Page.Context.AddCookiesAsync([new Cookie { Name = "mmca_theme", Value = theme, Url = BaseUrl }]);
        await Page.GotoAndWaitForBlazorAsync(path);

        // The toggle names the other mode once the stored one is applied.
        var toggle = string.Equals(theme, "dark", StringComparison.Ordinal) ? "Switch to light mode" : "Switch to dark mode";
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = toggle })).ToBeVisibleAsync();
    }

    private async Task TabIntoAsync(ILocator control)
    {
        for (var i = 0; i < MaxTabStops; i++)
        {
            if (await control.EvaluateAsync<bool>("e => e.contains(document.activeElement)"))
            {
                return;
            }

            await Page.Keyboard.PressAsync("Tab");
        }

        Assert.Fail("Tab never reached the control.");
    }

    private static string ReadScript()
    {
        using var stream = typeof(ControlFocusRingE2ETests).Assembly.GetManifestResourceStream("describe-focus-ring.js")
            ?? throw new InvalidOperationException("describe-focus-ring.js must be embedded as a resource (see the csproj)");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
