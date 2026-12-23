using System.Text.RegularExpressions;
using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace MMCA.Common.UI.E2E.Tests.Layout.Phone;

/// <summary>
/// A pinned message stays until the user deals with it, so on a phone it must leave the header usable:
/// it sits below the top row, and the bell and the menu button take their own taps.
/// </summary>
public sealed partial class PhoneToastE2ETests : GalleryAxeTestBase
{
    private const int PhoneHeight = 780;
    private const string ActionToast = "show-action-toast";
    private const string PersistentToast = "show-persistent-toast";

    public PhoneToastE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Theory]
    [InlineData(360, false, ActionToast)]
    [InlineData(360, true, ActionToast)]
    [InlineData(412, false, PersistentToast)]
    [InlineData(412, true, PersistentToast)]
    [InlineData(820, true, ActionToast)] // The mobile header shows up to 1023px, so a tablet has it too.
    public async Task PhoneWidth_APinnedMessage_SitsBelowTheHeader(int width, bool statusBarSpacer, string toast)
    {
        await GoToSignedInAsync(width, PhoneHeight, statusBarSpacer);

        var message = await ShowAsync(toast);

        var topRow = await PhoneShell.BoxAsync(Page.Locator(".top-row"));
        var box = await PhoneShell.BoxAsync(message);
        Assert.True(
            box.Y >= topRow.Y + topRow.Height,
            $"The message starts at {PhoneShell.Px(box.Y)}, over the header, which ends at {PhoneShell.Px(topRow.Y + topRow.Height)}.");
        Assert.True(box.Y + box.Height <= PhoneHeight, "The message must be fully on the screen.");
        Assert.True(box.X >= 0 && box.X + box.Width <= width, "The message must fit the phone width.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhoneWidth_WithAPinnedMessage_TheMenuButtonTakesTheTap(bool statusBarSpacer)
    {
        await GoToSignedInAsync(360, PhoneHeight, statusBarSpacer);
        await ShowAsync(ActionToast);
        var toggler = Page.Locator(".nav-toggler");

        Assert.Equal(string.Empty, await PhoneShell.TapInterceptorAsync(toggler));
        await TapAsync(toggler);

        await Expect(toggler).ToHaveAttributeAsync("aria-expanded", "true");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhoneWidth_WithAPinnedMessage_TheBellTakesTheTap(bool statusBarSpacer)
    {
        await GoToSignedInAsync(360, PhoneHeight, statusBarSpacer);
        await ShowAsync(ActionToast);
        var bell = Page.Locator(".toprow-actions .mud-badge-root button");

        Assert.Equal(string.Empty, await PhoneShell.TapInterceptorAsync(bell));
        await TapAsync(bell);

        await Expect(Page).ToHaveURLAsync(InboxUrl);
    }

    [Fact]
    public async Task DesktopWidth_APinnedMessage_KeepsItsPlaceAtTheTopCenter()
    {
        const int width = 1280;
        await GoToSignedInAsync(width, 800, statusBarSpacer: false);

        await ShowAsync(ActionToast);

        var container = await PhoneShell.BoxAsync(Page.Locator("#mud-snackbar-container"));
        Assert.Equal(24, container.Y);
        Assert.Equal(width / 2d, container.X + container.Width / 2d, tolerance: 1);
    }

    private async Task GoToSignedInAsync(int width, int height, bool statusBarSpacer)
    {
        await Page.Context.AddCookiesAsync([new Cookie { Name = "gallery_auth", Value = "1", Url = BaseUrl }]);
        await Page.SetViewportSizeAsync(width, height);
        await Page.GotoAndWaitForBlazorAsync("/interaction");
        if (statusBarSpacer)
        {
            await PhoneShell.AddStatusBarSpacerAsync(Page);
        }
    }

    private async Task<ILocator> ShowAsync(string buttonTestId)
    {
        await Page.GetByTestId(buttonTestId).ClickAsync();
        var message = Page.Locator(".mud-snackbar");
        await Expect(message).ToHaveCountAsync(1);
        await Expect(message).ToBeVisibleAsync();
        await Page.EvaluateAsync("() => window.scrollTo(0, 0)");
        return message;
    }

    // A raw tap at the control's center, so whatever lies on top receives it, as a finger would.
    private async Task TapAsync(ILocator locator)
    {
        var box = await PhoneShell.BoxAsync(locator);
        await Page.Mouse.ClickAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
    }

    [GeneratedRegex("/notifications/inbox$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex InboxUrl { get; }
}
