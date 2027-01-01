using System.Globalization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using static MMCA.Common.UI.Tests.Infrastructure.CssStylesheet;

namespace MMCA.Common.UI.Tests.Theme;

/// <summary>
/// A visible keyboard-focus indicator on every MudBlazor button (X-03, local test run 10, WCAG 2.4.7).
/// MudBlazor 9.11 gives <c>.mud-button-root</c> (MudButton and MudIconButton) and menu activators only a
/// faint hover tint on <c>:focus-visible</c>. MMCA.Common restored a ring for links, h1, the sidebar nav
/// and the DESKTOP app bar (<c>MainLayout.razor.css</c>, scoped to <c>.appbar-container</c>), which leaves
/// two gaps: in-content buttons at every width, and the phone-width top-row icon buttons in
/// <c>div.toprow-actions</c> (the app bar is hidden below 1024px). Same regex-on-the-stylesheet approach
/// as <see cref="LinkFocusIndicatorTests"/>. The global ring colour is deliberately not asserted; the
/// dark-chrome rings (the nav brand and the desktop app bar) are, because their escaped defect was a
/// primary-coloured ring on the primary-coloured chrome (ADC Run 6, X-03).
/// </summary>
public sealed partial class ButtonFocusIndicatorTests
{
    private const double MinimumOutlineWidthPx = 2;

    [Theory]
    [InlineData(".mud-button-root")]
    [InlineData(".mud-menu-activator")]
    [InlineData(".mud-rating-root")]
    public void AppCss_GivesMudButtonsAVisibleKeyboardFocusIndicator(string buttonSelector)
    {
        var css = CssComment.Replace(ReadEmbedded("app.css"), string.Empty);
        var focusSelector = buttonSelector + ":focus-visible";

        var bodies = RuleBodies(css, selector => selector.EndsWith(focusSelector, StringComparison.Ordinal));

        bodies.Should().NotBeEmpty(
            $"X-03 (WCAG 2.4.7): app.css must declare a global `{focusSelector}` rule; the only button ring today is "
            + "scoped to `.appbar-container` in MainLayout.razor.css, so in-content MudButton/MudIconButton/menu "
            + "activators show nothing but MudBlazor's faint hover tint when focused by keyboard");
        bodies.Should().Contain(
            body => DrawsAVisibleOutline(body),
            $"X-03 (WCAG 2.4.7): the `{focusSelector}` rule in app.css must declare an outline whose style is not "
            + "none/hidden and whose width is at least 2px");
    }

    /// <summary>
    /// In a checkbox, switch or radio the focused element is an invisible input INSIDE the drawn
    /// <c>.mud-icon-button</c>, so the button ring above never matches it; the rule has to look inside
    /// with <c>:has(:focus-visible)</c>. <c>:focus-within</c> does not qualify: it also matches a mouse click.
    /// </summary>
    [Fact]
    public void AppCss_GivesCheckboxesSwitchesAndRadiosAVisibleKeyboardFocusIndicator()
    {
        var css = CssComment.Replace(ReadEmbedded("app.css"), string.Empty);

        var bodies = RuleBodies(css, selector => ControlFocusSelector.IsMatch(selector));

        bodies.Should().Contain(
            body => DrawsAVisibleOutline(body),
            "WCAG 2.4.7: app.css must draw an outline of at least 2px on the control whose hidden input has the keyboard "
            + "focus, for example `.mud-icon-button:has(:focus-visible)`; MudBlazor only tints it, about 1.1-1.2:1");
    }

    /// <summary>
    /// The "Rows per page" select of a table or grid pager: the focused element sits inside the drawn
    /// input, and MudBlazor removes its outline without drawing another indicator.
    /// </summary>
    [Fact]
    public void AppCss_GivesThePagerSelectAVisibleKeyboardFocusIndicator()
    {
        var css = CssComment.Replace(ReadEmbedded("app.css"), string.Empty);

        var bodies = RuleBodies(
            css,
            selector => selector.Contains(".mud-table-pagination-select", StringComparison.Ordinal)
                && selector.EndsWith(":has(:focus-visible)", StringComparison.Ordinal));

        bodies.Should().Contain(
            body => DrawsAVisibleOutline(body),
            "WCAG 2.4.7: app.css must draw an outline of at least 2px on the pager's \"Rows per page\" select while it has "
            + "the keyboard focus");
    }

    [Theory]
    [InlineData(".mud-menu-item")]
    [InlineData(".mud-list-item")]
    public void AppCss_GivesMenuAndListItemsAVisibleKeyboardFocusIndicator(string itemSelector)
    {
        var css = CssComment.Replace(ReadEmbedded("app.css"), string.Empty);

        // MudBlazor puts .mud-list-item-clickable on clickable list items and on menu items alike.
        var bodies = RuleBodies(
            css,
            selector => selector.EndsWith(":focus-visible", StringComparison.Ordinal)
                && (selector.Contains(itemSelector, StringComparison.Ordinal)
                    || selector.Contains(".mud-list-item-clickable", StringComparison.Ordinal)));

        bodies.Should().Contain(
            body => DrawsAVisibleOutline(body),
            $"WCAG 2.4.7: app.css must draw an outline of at least 2px on a keyboard-focused `{itemSelector}`; MudBlazor "
            + "sets outline:0 on it and leaves only the hover tint");
    }

    [Fact]
    public void NavMenuCss_GivesTopRowActionButtonsAVisibleKeyboardFocusIndicator()
    {
        var css = CssComment.Replace(ReadEmbedded("NavMenu.razor.css"), string.Empty);

        var bodies = RuleBodies(
            css,
            selector => selector.Contains(".toprow-actions", StringComparison.Ordinal)
                && selector.Contains(":focus-visible", StringComparison.Ordinal)
                && TopRowButtonTarget.IsMatch(selector));

        bodies.Should().NotBeEmpty(
            "X-03 (WCAG 2.4.7): below 1024px the app bar (which carries the only button focus ring) is hidden and the "
            + "CultureSwitcher/ThemeToggle/app-bar icon buttons render in `div.toprow-actions` on the dark nav, so "
            + "NavMenu.razor.css needs a `.toprow-actions ::deep .mud-button-root:focus-visible` (or `.mud-icon-button`) rule");
        bodies.Should().Contain(
            body => DrawsAVisibleOutline(body),
            "X-03 (WCAG 2.4.7): the `.toprow-actions` button :focus-visible rule must declare an outline whose style is "
            + "not none/hidden and whose width is at least 2px");
    }

    [Theory]
    [InlineData("NavMenu.razor.css", ".nav-brand", ".nav-brand:focus-visible")]
    [InlineData("MainLayout.razor.css", ".appbar-container", ".mud-button-root:focus-visible")]
    [InlineData("MainLayout.razor.css", ".appbar-container", ".mud-menu-activator:focus-visible")]
    public void DarkChromeCss_DrawsAWhiteKeyboardFocusRing(string stylesheet, string scope, string focusSelector)
    {
        var css = CssComment.Replace(ReadEmbedded(stylesheet), string.Empty);

        var bodies = RuleBodies(
            css,
            selector => selector.StartsWith(scope, StringComparison.Ordinal)
                && selector.EndsWith(focusSelector, StringComparison.Ordinal));

        bodies.Should().NotBeEmpty(
            $"X-03 (WCAG 2.4.7): {stylesheet} must declare a `{scope} ... {focusSelector}` rule; without it the only ring "
            + "is the primary-coloured one in app.css, which is invisible on the dark nav brand row and app bar");
        bodies.Should().Contain(
            body => DrawsAVisibleOutline(body) && DrawsAWhiteOutline(body),
            $"X-03 (WCAG 2.4.7): the `{focusSelector}` rule in {stylesheet} must draw an outline at least 2px wide in white "
            + "(white, #fff or #ffffff), not the palette primary, so the ring reads on the dark chrome both palettes share");
    }

    /// <summary>
    /// True when the declarations resolve to a drawn outline: a style other than none/hidden (from the
    /// <c>outline</c> shorthand or <c>outline-style</c>) and a width of at least 2px (from the shorthand or
    /// <c>outline-width</c>; a shorthand with no width uses the initial <c>medium</c>).
    /// </summary>
    private static bool DrawsAVisibleOutline(string body)
    {
        string? style = null;
        double? width = null;

        foreach (Match declaration in Declaration.Matches(body))
        {
            var property = declaration.Groups["property"].Value.Trim().ToUpperInvariant();
            var value = Important.Replace(declaration.Groups["value"].Value, string.Empty).Trim();
            var tokens = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            switch (property)
            {
                case "OUTLINE":
                    style = tokens.FirstOrDefault(IsOutlineStyle) ?? "none";
                    width = tokens.Select(ParseWidth).FirstOrDefault(w => w is not null) ?? ParseWidth("medium");
                    break;
                case "OUTLINE-STYLE":
                    style = tokens.FirstOrDefault();
                    break;
                case "OUTLINE-WIDTH":
                    width = tokens.Select(ParseWidth).FirstOrDefault(w => w is not null);
                    break;
                default:
                    break;
            }
        }

        width ??= ParseWidth("medium");
        return style is not null
            && !string.Equals(style, "none", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(style, "hidden", StringComparison.OrdinalIgnoreCase)
            && width >= MinimumOutlineWidthPx;
    }

    /// <summary>
    /// True when the declarations resolve to a white outline colour: the colour token of the
    /// <c>outline</c> shorthand (the one that is neither a style nor a width) or <c>outline-color</c>,
    /// the last declaration winning.
    /// </summary>
    private static bool DrawsAWhiteOutline(string body)
    {
        string? color = null;

        foreach (Match declaration in Declaration.Matches(body))
        {
            var property = declaration.Groups["property"].Value.Trim().ToUpperInvariant();
            var value = Important.Replace(declaration.Groups["value"].Value, string.Empty).Trim();
            var tokens = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            switch (property)
            {
                case "OUTLINE":
                    color = tokens.FirstOrDefault(token => !IsOutlineStyle(token) && ParseWidth(token) is null);
                    break;
                case "OUTLINE-COLOR":
                    color = value;
                    break;
                default:
                    break;
            }
        }

        return color is not null && WhiteColor.IsMatch(color);
    }

    private static bool IsOutlineStyle(string token) =>
        OutlineStyleKeyword.IsMatch(token);

    private static double? ParseWidth(string token)
    {
        switch (token.ToUpperInvariant())
        {
            case "THIN":
                return 1;
            case "MEDIUM":
                return 3;
            case "THICK":
                return 5;
            case "0":
                return 0;
            default:
                break;
        }

        var match = Length.Match(token);
        if (!match.Success)
        {
            return null;
        }

        var number = double.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
        return string.Equals(match.Groups["unit"].Value, "px", StringComparison.OrdinalIgnoreCase)
            ? number
            : number * 16;
    }

    [GeneratedRegex(@"!\s*important", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Important { get; }

    [GeneratedRegex(@"^(none|hidden|auto|solid|dashed|dotted|double|groove|ridge|inset|outset)$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OutlineStyleKeyword { get; }

    [GeneratedRegex(@"^(?<number>\d+(\.\d+)?)(?<unit>px|rem|em)$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Length { get; }

    [GeneratedRegex(@"^(white|#fff|#ffffff)$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WhiteColor { get; }

    [GeneratedRegex(@"\.mud-(icon-button|button-root|switch-base|checkbox|radio|switch)\S*:has\([^)]*:focus-visible\)", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ControlFocusSelector { get; }

    // The top-row actions are MudIconButtons (and MudMenu activators wrapping them).
    [GeneratedRegex(@"\.mud-button-root|\.mud-icon-button|\.mud-menu-activator|\bbutton\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TopRowButtonTarget { get; }
}
