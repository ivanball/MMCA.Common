using System.Globalization;
using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace MMCA.Common.UI.E2E.Tests;

/// <summary>
/// Render-smoke + WCAG 2.1 AA accessibility scans for the shared Notification pages, rendered against
/// the gallery's stubbed notification extension points (the pages are discovered from the MMCA.Common.UI assembly).
/// </summary>
public sealed class NotificationPagesE2ETests : GalleryAxeTestBase
{
    public NotificationPagesE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Fact]
    public async Task NotificationHistory_Renders_AndHasNoWcag21AaViolations()
    {
        await SeedSignedInCookieAsync();
        await Page.GotoAndWaitForBlazorAsync("/notifications");

        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Send New Notification" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Welcome to MMCA").First).ToBeVisibleAsync();

        // The history pages through MudPagination, which renders no "rows per page" select, so the page
        // is held to the full rule set with no pager-combobox exception.
        await Page.AssertNoAccessibilityViolationsAsync(AxeOptions.Wcag21Aa);
    }

    // Run 26 O-15: the first row lists two phone platforms, whose labels once sat side by side and pushed
    // every value of the table off a phone screen.
    [Fact]
    public async Task NotificationHistory_AtPhoneWidth_KeepsEveryValueOnTheScreen()
    {
        await SeedSignedInCookieAsync();
        await Page.SetViewportSizeAsync(412, 915);
        await Page.GotoAndWaitForBlazorAsync("/notifications");
        await Expect(Page.GetByText("iPhone: partly failed (2 of 3 batches)")).ToBeVisibleAsync();

        var overflow = await Page.Locator(".mud-table-container").EvaluateAsync<int>("e => e.scrollWidth - e.clientWidth");

        Assert.True(overflow <= 0, string.Create(CultureInfo.InvariantCulture, $"The table is {overflow}px wider than its box."));
    }

    [Fact]
    public async Task NotificationInbox_Renders_AndHasNoWcag21AaViolations()
    {
        await SeedSignedInCookieAsync();
        await Page.GotoAndWaitForBlazorAsync("/notifications/inbox");

        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Mark All as Read" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Welcome to MMCA").First).ToBeVisibleAsync();

        await Page.AssertNoAccessibilityViolationsAsync(AxeOptions.Wcag21Aa);
    }

    [Fact]
    public async Task NotificationInboxDeepLink_ToAnUnknownNotification_DegradesToThePlainInbox()
    {
        // The typed deep link /notifications/inbox/{Id:int} (rubric §25). The gallery's stub inbox
        // holds ids 1 and 2, so 123 is a well-formed id that is simply not on the loaded page: the
        // page must render the ordinary inbox, with nothing highlighted and no error surface, since
        // the user can do nothing about a stale link.
        await SeedSignedInCookieAsync();
        await Page.GotoAndWaitForBlazorAsync("/notifications/inbox/123");

        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Mark All as Read" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Welcome to MMCA").First).ToBeVisibleAsync();
        await Expect(Page.Locator(".notification-card.deep-linked")).ToHaveCountAsync(0);

        await Page.AssertNoAccessibilityViolationsAsync(AxeOptions.Wcag21Aa);
    }

    [Fact]
    public async Task NotificationInboxDeepLink_ToAKnownNotification_HighlightsThatCard()
    {
        await SeedSignedInCookieAsync();
        await Page.GotoAndWaitForBlazorAsync("/notifications/inbox/2");

        var highlighted = Page.Locator(".notification-card.deep-linked");
        await Expect(highlighted).ToHaveCountAsync(1);
        await Expect(highlighted).ToHaveAttributeAsync("id", "notification-2");

        await Page.AssertNoAccessibilityViolationsAsync(AxeOptions.Wcag21Aa);
    }

    [Fact]
    public async Task NotificationCompose_Renders_AndHasNoWcag21AaViolations()
    {
        await SeedSignedInCookieAsync();
        await Page.GotoAndWaitForBlazorAsync("/notifications/send");

        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Send to All Recipients" })).ToBeVisibleAsync();
        await Expect(Page.GetByLabel("Title")).ToBeVisibleAsync();

        await Page.AssertNoAccessibilityViolationsAsync(AxeOptions.Wcag21Aa);
    }

    // The notification pages carry a real [Authorize] (rubric §25); the gallery's cookie-toggled
    // fake scheme (GalleryFakeAuthenticationHandler) signs these scans in so the guarded pages
    // render, while the login/register/components scans stay deliberately anonymous.
    private Task SeedSignedInCookieAsync() =>
        Page.Context.AddCookiesAsync(
        [
            new Cookie
            {
                Name = "gallery_auth",
                Value = "1",
                Url = BaseUrl,
            },
        ]);
}
