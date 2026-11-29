using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Layout;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Capabilities.Interop;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Navigation;

/// <summary>
/// The layout's two Logout controls (the app bar button in <see cref="MainLayout"/> and the menu link in
/// <see cref="NavMenu"/>) signed out and then force-loaded <c>/login</c>. On an <c>[Authorize]</c> page
/// the sign-out re-rendered the page into <c>RedirectToLogin</c>, whose own navigation to
/// <c>/login?returnUrl=...</c> went first, so a sign-out from a protected page navigated twice and the
/// next person to sign in was sent back to the previous user's page. Through <c>SignOutNavigator</c>
/// each ends in exactly one forced navigation to <c>/login</c>.
/// </summary>
public sealed class LayoutSignOutTests : BunitTestBase
{
    private const string ProtectedRoute = "/orders/7";
    private const string LoginRoute = "/login";

    private readonly Mock<IAuthUIService> _auth = new();

    public LayoutSignOutTests()
    {
        Services.AddSingleton(_auth.Object);
        Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();
        Services.AddSingleton<IOptions<LayoutSettings>>(Options.Create(new LayoutSettings { BrandName = "TestBrand" }));
        Services.AddSingleton<IOptions<LegalSettings>>(Options.Create(new LegalSettings()));
    }

    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    [Fact]
    public async Task MainLayoutLogout_FromAProtectedPage_EndsInOneNavigationToLogin()
    {
        Navigation.NavigateTo(ProtectedRoute);
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var cut = RenderAs<MainLayout>(TestPrincipal.AuthenticatedUser(), _ => { });
        var page = ProtectedPageStandIn.Render(this, Navigation, _auth, () => SetUser(Anonymous));

        var click = cut.FindAll(".appbar-text-actions button")
            .Single(b => b.TextContent.Contains("Logout", StringComparison.OrdinalIgnoreCase))
            .ClickAsync(new MouseEventArgs());

        AssertOneForcedNavigationToLogin(await page.CompleteSignOutAsync(LoginRoute));
        await click;
    }

    [Fact]
    public async Task NavMenuLogout_FromAProtectedPage_EndsInOneNavigationToLogin()
    {
        Navigation.NavigateTo(ProtectedRoute);
        RenderMudProviders(); // CultureSwitcher's MudMenu (mobile top-row) needs the popover provider.
        var cut = RenderAs<NavMenu>(TestPrincipal.AuthenticatedUser(), _ => { });
        var page = ProtectedPageStandIn.Render(this, Navigation, _auth, () => SetUser(Anonymous));

        // An OnClick-only MudNavLink (no Href) renders as a <div class="mud-nav-link">, not an anchor.
        var click = cut.FindAll(".mud-nav-link")
            .First(e => e.TextContent.Contains("Logout", StringComparison.OrdinalIgnoreCase))
            .ClickAsync(new MouseEventArgs());

        AssertOneForcedNavigationToLogin(await page.CompleteSignOutAsync(LoginRoute));
        await click;
    }

    private static void AssertOneForcedNavigationToLogin(IReadOnlyList<NavigationHistory> navigations)
    {
        navigations.Should().ContainSingle("RedirectToLogin stands down while the sign-out owns the navigation");
        navigations[0].Uri.Should().Be(LoginRoute);
        navigations[0].Options.ForceLoad.Should().BeTrue("a sign-out discards the session's in-memory state");
    }
}
