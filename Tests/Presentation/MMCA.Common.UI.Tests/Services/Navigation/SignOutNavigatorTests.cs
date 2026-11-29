using System.Security.Claims;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Components.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Navigation;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Navigation;

/// <summary>
/// Store run 6 D1: "Delete my account" signed out and then force-loaded "/", but the sign-out flipped
/// the auth state, the <c>[Authorize]</c> page re-rendered into <see cref="RedirectToLogin"/>, and
/// that component's own forced navigation to <c>/login?returnUrl=%2Fprofile</c> reached the browser
/// first. These tests render the real chain (a cascading auth state over an <see cref="AuthorizeView"/>
/// whose not-authorized branch is <see cref="RedirectToLogin"/>, as <c>Routes.razor</c> does) and
/// make the sign-out double flip the user to anonymous and wait for the redirect to render, which is
/// the order the browser saw.
/// </summary>
public sealed class SignOutNavigatorTests : BunitTestBase
{
    private static readonly ClaimsPrincipal SignedIn =
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "shopper")], "test"));

    private readonly Mock<IAuthUIService> _authService = new();

    public SignOutNavigatorTests()
    {
        Services.AddSingleton(_authService.Object);
        Services.AddScoped<SignOutNavigator>();
    }

    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    [Fact]
    public async Task SignOutAsync_FromAProtectedPage_EndsInExactlyOneNavigation_ToTheDestination()
    {
        Navigation.NavigateTo("/profile");
        var cut = RenderProtectedPage();
        SignOutFlipsToAnonymousAndRendersTheRedirect(cut);
        var before = Navigation.History.Count;

        await Services.GetRequiredService<SignOutNavigator>().SignOutAsync("/");

        var navigations = Navigation.History.Take(Navigation.History.Count - before).ToList();
        navigations.Should().ContainSingle("the redirect must stand down while the sign-out owns the navigation");
        navigations[0].Uri.Should().Be("/");
        navigations[0].Options.ForceLoad.Should().BeTrue("a sign-out discards the session's in-memory state");
    }

    [Fact]
    public async Task PlainLogoutThenNavigate_FromAProtectedPage_IsRacedByTheLoginRedirect()
    {
        // The shape the navigator replaces, kept as the evidence for why it exists: the redirect
        // navigates first, to the login page, offering to return to the page just left.
        Navigation.NavigateTo("/profile");
        var cut = RenderProtectedPage();
        SignOutFlipsToAnonymousAndRendersTheRedirect(cut);
        var before = Navigation.History.Count;

        await _authService.Object.LogoutAsync();
        Navigation.NavigateTo("/", forceLoad: true);

        // History is newest first, so the oldest of the new entries is the last of them.
        var navigations = Navigation.History.Take(Navigation.History.Count - before).ToList();
        navigations.Should().HaveCount(2);
        navigations[^1].Uri.Should().Be("/login?returnUrl=" + Uri.EscapeDataString("/profile"));
    }

    [Fact]
    public async Task SignOutAsync_WithAnUnsafeDestination_LandsOnTheRoot()
    {
        _authService.Setup(a => a.LogoutAsync()).Returns(Task.CompletedTask);

        await Services.GetRequiredService<SignOutNavigator>().SignOutAsync("https://evil.example/");

        Navigation.History.Should().ContainSingle().Which.Uri.Should().Be("/");
    }

    [Fact]
    public async Task SignOutAsync_WhenTheSignOutThrows_ReleasesTheClaim_SoTheLoginRedirectStillWorks()
    {
        _authService.Setup(a => a.LogoutAsync()).ThrowsAsync(new InvalidOperationException("storage gone"));
        var navigator = Services.GetRequiredService<SignOutNavigator>();

        var act = () => navigator.SignOutAsync("/");

        await act.Should().ThrowAsync<InvalidOperationException>();
        navigator.IsSigningOut.Should().BeFalse();
        Navigation.History.Should().BeEmpty("no destination is reached when the sign-out failed");

        Render<RedirectToLogin>();
        Navigation.Uri.Should().Be("http://localhost/login");
    }

    // An AuthorizeView under a live cascading auth state, as Routes.razor's AuthorizeRouteView renders
    // a protected page: authorized content while signed in, RedirectToLogin once anonymous.
    private IRenderedComponent<CascadingAuthenticationState> RenderProtectedPage()
    {
        SetUser(SignedIn);

        return Render<CascadingAuthenticationState>(state => state.AddChildContent<AuthorizeView>(view => view
            .Add(v => v.Authorized, _ => builder => builder.AddContent(0, "Profile"))
            .Add(v => v.NotAuthorized, _ => builder =>
            {
                builder.OpenComponent<RedirectToLogin>(0);
                builder.CloseComponent();
            })));
    }

    // What the real sign-out does to the page: the auth state turns anonymous, and the protected page
    // re-renders into the redirect before LogoutAsync returns to its caller.
    private void SignOutFlipsToAnonymousAndRendersTheRedirect(IRenderedComponent<CascadingAuthenticationState> cut) =>
        _authService.Setup(a => a.LogoutAsync()).Returns(() =>
        {
            SetUser(Anonymous);
            cut.WaitForAssertion(() => cut.FindComponents<RedirectToLogin>().Should().ContainSingle());
            return Task.CompletedTask;
        });
}
