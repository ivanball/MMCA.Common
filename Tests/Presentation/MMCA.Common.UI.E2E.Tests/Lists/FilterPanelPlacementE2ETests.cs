using System.Globalization;
using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace MMCA.Common.UI.E2E.Tests.Lists;

/// <summary>
/// The filter box of a table stays inside the window (Store manual test run 7). MudBlazor makes it
/// 700px wide and moves it to the other side of the filter button only when that side has room for
/// 700px, so with less than that on both sides it ran off the right edge.
/// </summary>
public sealed class FilterPanelPlacementE2ETests : GalleryAxeTestBase
{
    public FilterPanelPlacementE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Theory]
    [InlineData(1000, "Email")]
    [InlineData(1000, "Role")]
    [InlineData(1132, "Email")]
    [InlineData(1132, "Role")]
    [InlineData(1280, "Email")]
    [InlineData(1440, "Email")]
    [InlineData(1440, "Role")]
    public async Task FilterBox_OpenedFromAColumn_StaysInsideTheWindow(int width, string column)
    {
        await Page.SetViewportSizeAsync(width, 900);
        await Page.GotoAndWaitForBlazorAsync("/admin/users");

        // A real mouse click: MudBlazor places the box at the pointer, and a scripted click has none.
        var header = Page.GetByRole(AriaRole.Columnheader, new() { Name = column });
        await header.HoverAsync();
        await header.Locator("button.filter-button").ClickAsync();

        var panel = Page.Locator(".filters-panel.mud-popover-open");
        await Expect(panel).ToBeVisibleAsync();
        await Expect(panel.GetByRole(AriaRole.Textbox).First).ToBeVisibleAsync();

        var box = await panel.BoundingBoxAsync();
        Assert.NotNull(box);
        Assert.True(
            box.X >= 0 && box.X + box.Width <= width,
            string.Create(CultureInfo.InvariantCulture, $"the box spans {box.X:0} to {box.X + box.Width:0} in a {width}px window"));

        var cutOff = await panel.EvaluateAsync<int>("panel => panel.scrollWidth - panel.clientWidth");
        Assert.True(cutOff <= 1, string.Create(CultureInfo.InvariantCulture, $"the fields are {cutOff}px wider than the box"));
    }
}
