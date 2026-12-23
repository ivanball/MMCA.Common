using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace MMCA.Common.UI.E2E.Tests.Layout.Phone;

/// <summary>
/// The open hamburger menu on a phone, in the app (a status-bar spacer above the shell) and on the web
/// (no spacer). Page scrolling is locked while the menu is open, so a menu that ends below the screen
/// has rows nobody can reach; and the menu closes when a destination is chosen, not when a group is
/// expanded or collapsed.
/// </summary>
public sealed class PhoneMenuE2ETests : GalleryAxeTestBase
{
    private const int PhoneWidth = 360;

    /// <summary>Short enough that the signed-in menu is longer than the screen, as an organizer's is.</summary>
    private const int PhoneHeight = 480;

    /// <summary>Sub-pixel layout tolerance.</summary>
    private const double Tolerance = 1;

    private const string GroupHeading = "#nav-menu .mud-nav-group > button.mud-nav-link";

    public PhoneMenuE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    // The gallery's signed-in menu ends with the Notifications group, the row an organizer could not open.
    [Theory]
    [InlineData(0)]
    [InlineData(48)]
    public async Task WithAStatusBarSpacer_TheLastMenuRow_ScrollsIntoTheViewport_AndTakesTheTap(int navigationBar)
    {
        await GoToSignedInPhoneHomeAsync();
        await PhoneShell.AddStatusBarSpacerAsync(Page, navigationBar);
        await OpenMenuAsync();

        var lastRow = await ScrollMenuToItsEndAsync();

        var box = await PhoneShell.BoxAsync(lastRow);
        var usableBottom = PhoneHeight - navigationBar;
        Assert.True(
            box.Y + box.Height <= usableBottom + Tolerance,
            $"The last menu row ends at {PhoneShell.Px(box.Y + box.Height)}, below the usable screen bottom "
            + $"{PhoneShell.Px(usableBottom)}, with the menu scrolled to its end.");
        Assert.Equal(string.Empty, await PhoneShell.TapInterceptorAsync(lastRow));
    }

    [Fact]
    public async Task WithAStatusBarSpacer_TheMenuEndsAtTheViewportBottom()
    {
        await GoToSignedInPhoneHomeAsync();
        await PhoneShell.AddStatusBarSpacerAsync(Page);
        await OpenMenuAsync();

        await AssertMenuEndsAtTheViewportBottomAsync();
    }

    // A web head renders no spacer, so the brand row starts at the top whatever the device inset is: a
    // menu shortened by the inset alone would leave a strip of the page uncovered below it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutASpacer_ADeviceInsetDoesNotShortenTheMenu(bool environmentInset)
    {
        await GoToSignedInPhoneHomeAsync();
        if (environmentInset)
        {
            await OverrideTopInsetAsync();
        }
        else
        {
            await Page.EvaluateAsync(
                "px => document.documentElement.style.setProperty('--mmca-status-bar-fallback', px + 'px')", PhoneShell.StatusBar);
        }

        await OpenMenuAsync();

        await AssertMenuEndsAtTheViewportBottomAsync();
        var lastRow = await ScrollMenuToItsEndAsync();
        Assert.Equal(string.Empty, await PhoneShell.TapInterceptorAsync(lastRow));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheBackdropOfTheOpenMenu_StartsWhereTheTopRowEnds(bool spacer)
    {
        await GoToSignedInPhoneHomeAsync();
        if (spacer)
        {
            await PhoneShell.AddStatusBarSpacerAsync(Page);
        }

        await OpenMenuAsync();

        var topRow = await PhoneShell.BoxAsync(Page.Locator(".top-row"));
        var backdrop = await PhoneShell.BoxAsync(Page.Locator(".nav-backdrop"));
        Assert.True(
            Math.Abs(backdrop.Y - (topRow.Y + topRow.Height)) <= Tolerance,
            $"The backdrop starts at {PhoneShell.Px(backdrop.Y)}, but the top row ends at {PhoneShell.Px(topRow.Y + topRow.Height)}.");
        Assert.True(
            Math.Abs(backdrop.Y + backdrop.Height - PhoneHeight) <= Tolerance,
            $"The backdrop ends at {PhoneShell.Px(backdrop.Y + backdrop.Height)}, not at the viewport bottom.");
    }

    [Fact]
    public async Task ATapOnAGroupHeading_TogglesTheGroup_AndKeepsTheMenuOpen()
    {
        await GoToSignedInPhoneHomeAsync();
        await OpenMenuAsync();
        var toggler = Page.Locator(".nav-toggler");
        var heading = Page.Locator(GroupHeading);
        await Expect(heading).ToHaveAttributeAsync("aria-expanded", "false");

        await heading.ClickAsync();

        await Expect(heading).ToHaveAttributeAsync("aria-expanded", "true");
        Assert.True(await toggler.IsCheckedAsync(), "A tap on a group heading closed the menu.");
        await Expect(Page.Locator("#nav-menu .mud-nav-group a.mud-nav-link")).ToBeVisibleAsync();

        await heading.ClickAsync();

        await Expect(heading).ToHaveAttributeAsync("aria-expanded", "false");
        Assert.True(await toggler.IsCheckedAsync(), "Collapsing a group closed the menu.");
    }

    // Read in the same script turn as the click, before Blazor navigates, so the page change cannot be
    // what closed the menu. Logout is a nav link with no href, and the last case sits inside a group.
    [Theory]
    [InlineData("#nav-menu a.mud-nav-link[href='/components']")]
    [InlineData("#nav-menu .nav-auth-section .mud-nav-link:not([href])")]
    [InlineData("#nav-menu .mud-nav-group a.mud-nav-link")]
    public async Task ATapOnADestination_ClosesTheMenu(string destination)
    {
        await GoToSignedInPhoneHomeAsync();
        await OpenMenuAsync();
        var link = Page.Locator(destination);
        await Expect(link).ToHaveCountAsync(1);

        var stillOpen = await link.EvaluateAsync<bool>(
            "e => { e.click(); return document.querySelector('.nav-toggler').checked; }");

        Assert.False(stillOpen, $"A tap on {destination} left the menu open.");
    }

    private async Task AssertMenuEndsAtTheViewportBottomAsync()
    {
        var menu = await PhoneShell.BoxAsync(Page.Locator("#nav-menu"));
        Assert.True(
            Math.Abs(menu.Y + menu.Height - PhoneHeight) <= Tolerance,
            $"The open menu ends at {PhoneShell.Px(menu.Y + menu.Height)}, but the viewport ends at {PhoneShell.Px(PhoneHeight)}.");
    }

    private async Task<ILocator> ScrollMenuToItsEndAsync()
    {
        var overflow = await Page.EvaluateAsync<int>(
            "() => { const m = document.querySelector('#nav-menu'); m.scrollTop = m.scrollHeight; return m.scrollHeight - m.clientHeight; }");
        Assert.True(overflow > 0, "The gallery menu fits the phone screen, so its last row proves nothing.");

        var heading = Page.Locator(GroupHeading);
        await Expect(heading).ToHaveCountAsync(1);
        return heading;
    }

    /// <summary>Gives <c>env(safe-area-inset-top)</c> a value, which only Chromium's DevTools protocol can.</summary>
    private async Task OverrideTopInsetAsync()
    {
        Assert.SkipUnless(
            string.Equals(E2ETestConfiguration.Browser, "chromium", StringComparison.OrdinalIgnoreCase),
            "Only Chromium can emulate a safe-area inset.");

        var session = await Page.Context.NewCDPSessionAsync(Page);
        await session.SendAsync(
            "Emulation.setSafeAreaInsetsOverride",
            new Dictionary<string, object> { ["insets"] = new { top = PhoneShell.StatusBar, topMax = PhoneShell.StatusBar } });

        var inset = await Page.EvaluateAsync<double>(
            "() => { const p = document.createElement('div'); p.style.cssText = 'position:fixed;height:env(safe-area-inset-top, 0px)'; document.body.append(p); const h = p.getBoundingClientRect().height; p.remove(); return h; }");
        Assert.Equal(PhoneShell.StatusBar, inset);
    }

    private async Task GoToSignedInPhoneHomeAsync()
    {
        await Page.Context.AddCookiesAsync([new Cookie { Name = "gallery_auth", Value = "1", Url = BaseUrl }]);
        await Page.SetViewportSizeAsync(PhoneWidth, PhoneHeight);
        await Page.GotoAndWaitForBlazorAsync("/");
        await Expect(Page.Locator(".nav-toggler")).ToBeVisibleAsync();
        await Expect(Page.Locator(GroupHeading)).ToBeAttachedAsync();
    }

    private async Task OpenMenuAsync()
    {
        await Page.Locator(".nav-toggler").CheckAsync();

        // The menu slides open over 0.3s; measure it at rest.
        await Page.WaitForFunctionAsync(
            "() => document.querySelector('#nav-menu').getAnimations().length === 0 && getComputedStyle(document.querySelector('#nav-menu')).opacity === '1'");
    }
}
