using AwesomeAssertions;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Components.Auth;
using MMCA.Common.UI.Services.Auth;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Auth;

/// <summary>
/// bUnit tests for <see cref="RedirectToLogin"/> — verifies it redirects to the login page on init
/// and carries a sanitized <c>returnUrl</c> for the originating protected page.
/// </summary>
public sealed class RedirectToLoginTests : BunitTestBase
{
    // The redirect asks for the SignOutNavigator the base registers, which needs a sign-out to wrap.
    public RedirectToLoginTests() => Services.AddSingleton(Mock.Of<IAuthUIService>());

    [Fact]
    public void WhenAtRoot_RedirectsToLoginWithoutReturnUrl()
    {
        var nav = Services.GetRequiredService<NavigationManager>();

        RenderUnderTest<RedirectToLogin>(_ => { });

        nav.Uri.Should().Be("http://localhost/login");
    }

    [Fact]
    public void WhenOnProtectedPage_RedirectsToLoginWithEncodedReturnUrl()
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/events/5");

        RenderUnderTest<RedirectToLogin>(_ => { });

        nav.Uri.Should().Be("http://localhost/login?returnUrl=" + Uri.EscapeDataString("/events/5"));
    }

    [Fact]
    public void TheRefusedPage_LeavesNoHistoryEntry_SoBackDoesNotRedirectAgain()
    {
        var nav = (BunitNavigationManager)Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/events/5");

        RenderUnderTest<RedirectToLogin>(_ => { });

        nav.History.First().Options.ReplaceHistoryEntry.Should().BeTrue();
    }
}
