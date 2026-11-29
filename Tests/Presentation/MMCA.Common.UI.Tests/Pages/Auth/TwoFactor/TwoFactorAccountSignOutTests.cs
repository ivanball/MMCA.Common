using System.Web;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components.Web;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Tests.Services.Navigation;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.TwoFactor;

/// <summary>
/// The two-factor page is <c>[Authorize]</c>, and its "sign in again" step signed out and then
/// force-loaded <c>/login?reason=...</c>. The sign-out re-rendered the page into <c>RedirectToLogin</c>,
/// whose own navigation to <c>/login?returnUrl=%2Fprofile%2Ftwo-factor</c> went first, so the sign-in
/// page lost the notice explaining why the user was there. Through <c>SignOutNavigator</c> the step
/// ends in exactly one navigation, to the URL the page built, reason and return address intact.
/// </summary>
public sealed class TwoFactorAccountSignOutTests : TwoFactorAccountTestsBase
{
    [Fact]
    public async Task SignInAgain_AfterARecentSignInRefusal_EndsInOneNavigation_WithItsReasonIntact()
    {
        TwoFactor
            .Setup(t => t.BeginEnrollmentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Refused<TwoFactorSetupResponse>(RecentSignInCode, "Sign in again first."));
        var cut = RenderPage("/profile/two-factor?required=true&returnUrl=%2Fadmin%2Fusers");
        var page = ProtectedPageStandIn.Render(this, Navigation, Auth, () => SetUser(Anonymous));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid='two-factor-begin']"));
        await cut.Find("[data-testid='two-factor-begin']").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid='two-factor-sign-in-again']"));

        var click = cut.Find("[data-testid='two-factor-sign-in-again']").ClickAsync(new MouseEventArgs());

        var expected = "/login?reason=two-factor-required&returnUrl=" + Uri.EscapeDataString("/admin/users");
        var navigations = await page.CompleteSignOutAsync(expected);
        await click;
        navigations.Should().ContainSingle("RedirectToLogin stands down while the sign-out owns the navigation");
        AssertSignInTarget(navigations[0], "two-factor-required", "/admin/users");
    }

    [Fact]
    public async Task ContinueAfterEnabling_EndsInOneNavigation_WithItsReasonIntact()
    {
        var cut = RenderPage();
        var page = ProtectedPageStandIn.Render(this, Navigation, Auth, () => SetUser(Anonymous));
        Begin(cut);
        ConfirmWith(cut, "123456");
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid='two-factor-recovery-codes-continue']"));
        CheckSaved(cut);

        var click = cut.Find("[data-testid='two-factor-recovery-codes-continue']").ClickAsync(new MouseEventArgs());

        var navigations = await page.CompleteSignOutAsync("/login?reason=two-factor-enabled");
        await click;
        navigations.Should().ContainSingle("RedirectToLogin stands down while the sign-out owns the navigation");
        AssertSignInTarget(navigations[0], "two-factor-enabled", returnUrl: null);
    }

    private static void AssertSignInTarget(NavigationHistory navigation, string reason, string? returnUrl)
    {
        navigation.Options.ForceLoad.Should().BeTrue("the new sign-in must start from a fresh load");
        var target = new Uri(new Uri("http://localhost/"), navigation.Uri);
        target.AbsolutePath.Should().Be("/login");
        var query = HttpUtility.ParseQueryString(target.Query);
        query["reason"].Should().Be(reason);
        query["returnUrl"].Should().Be(returnUrl);
    }
}
