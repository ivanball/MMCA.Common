using System.Globalization;
using Microsoft.Playwright;
using Xunit;

namespace MMCA.Common.UI.E2E.Tests.Layout.Phone;

/// <summary>
/// Puts the gallery into the shape of a MAUI head on a phone, and measures the shell. A head's
/// <c>index.html</c> renders <c>&lt;div class="status-bar-safe-area"&gt;</c> before the app, and
/// <c>theme-prepaint.js</c> sets <c>--mmca-status-bar-fallback</c> and <c>--mmca-navigation-bar-fallback</c>
/// from the native bar heights; a web head renders no spacer.
/// </summary>
internal static class PhoneShell
{
    /// <summary>The CSS pixels an Android status bar and three-button navigation bar take.</summary>
    public const int StatusBar = 48;

    /// <summary>Adds the head's status-bar spacer above the app and the native bar heights.</summary>
    /// <param name="page">The page, already loaded.</param>
    /// <param name="navigationBar">The navigation bar height in CSS pixels, 0 for gesture navigation.</param>
    public static async Task AddStatusBarSpacerAsync(IPage page, int navigationBar = 0)
    {
        await page.EvaluateAsync(
            "bars => { const root = document.documentElement.style; "
            + "root.setProperty('--mmca-status-bar-fallback', bars[0] + 'px'); "
            + "root.setProperty('--mmca-navigation-bar-fallback', bars[1] + 'px'); "
            + "const spacer = document.createElement('div'); spacer.className = 'status-bar-safe-area'; "
            + "document.body.prepend(spacer); }",
            new[] { StatusBar, navigationBar });

        var height = (await BoxAsync(page.Locator(".status-bar-safe-area"))).Height;
        Assert.Equal(StatusBar, height);
    }

    /// <summary>The element's box; fails when it renders none.</summary>
    /// <param name="locator">The element.</param>
    /// <returns>The box in CSS pixels, relative to the viewport.</returns>
    public static async Task<LocatorBoundingBoxResult> BoxAsync(ILocator locator)
    {
        var box = await locator.BoundingBoxAsync();
        Assert.NotNull(box);
        return box;
    }

    /// <summary>Whether a tap on the center of the element reaches it (or a descendant), and what gets it otherwise.</summary>
    /// <param name="locator">The element.</param>
    /// <returns>An empty string when the element gets the tap, else a description of the element that does.</returns>
    public static Task<string> TapInterceptorAsync(ILocator locator) =>
        locator.EvaluateAsync<string>(
            "e => { const r = e.getBoundingClientRect(); "
            + "const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2); "
            + "if (hit && e.contains(hit)) { return ''; } "
            + "return hit ? hit.tagName + '.' + hit.getAttribute('class') : 'nothing (outside the viewport)'; }");

    /// <summary>Formats a pixel value for a failure message.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The invariant text.</returns>
    public static string Px(double value) => string.Create(CultureInfo.InvariantCulture, $"{value:0.#}px");
}
