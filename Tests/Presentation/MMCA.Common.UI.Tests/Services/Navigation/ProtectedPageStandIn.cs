using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components.Authorization;
using MMCA.Common.UI.Components.Auth;
using MMCA.Common.UI.Services.Auth;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Navigation;

/// <summary>
/// What <c>Routes.razor</c> renders for an <c>[Authorize]</c> page (authorized content while signed in,
/// <see cref="RedirectToLogin"/> once anonymous), rendered beside a component whose sign-out is under
/// test, plus a sign-out double that flips the user to anonymous and holds the sign-out open until that
/// redirect has rendered. That is the order the browser saw: the redirect's own navigation was issued
/// while the sign-out was still in flight, ahead of the caller's.
/// </summary>
internal sealed class ProtectedPageStandIn
{
    private readonly TaskCompletionSource _signOut = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IRenderedComponent<CascadingAuthenticationState> _page;
    private readonly BunitNavigationManager _navigation;
    private readonly Action _flipToAnonymous;
    private int _navigationsBefore;

    private ProtectedPageStandIn(
        IRenderedComponent<CascadingAuthenticationState> page,
        BunitNavigationManager navigation,
        Action flipToAnonymous)
    {
        _page = page;
        _navigation = navigation;
        _flipToAnonymous = flipToAnonymous;
    }

    /// <summary>
    /// Renders the protected page under the current (signed-in) user and makes
    /// <paramref name="auth"/>'s <c>LogoutAsync</c> run <paramref name="flipToAnonymous"/> and stay open.
    /// </summary>
    /// <param name="context">The test's bUnit context.</param>
    /// <param name="navigation">The context's navigation manager.</param>
    /// <param name="auth">The sign-out double the component under test signs out through.</param>
    /// <param name="flipToAnonymous">Turns the test's auth state anonymous, as the real sign-out does.</param>
    /// <returns>The stand-in, to drive with <see cref="CompleteSignOutAsync"/>.</returns>
    public static ProtectedPageStandIn Render(
        BunitContext context,
        BunitNavigationManager navigation,
        Mock<IAuthUIService> auth,
        Action flipToAnonymous)
    {
        var standIn = Render(context, navigation, flipToAnonymous);
        auth.Setup(a => a.LogoutAsync()).Returns(standIn.SignOutInFlightAsync);
        return standIn;
    }

    /// <summary>
    /// Renders the protected page under the current (signed-in) user; the test wires
    /// <see cref="SignOutInFlightAsync"/> into whichever sign-out call the component makes.
    /// </summary>
    /// <param name="context">The test's bUnit context.</param>
    /// <param name="navigation">The context's navigation manager.</param>
    /// <param name="flipToAnonymous">Turns the test's auth state anonymous, as the real sign-out does.</param>
    /// <returns>The stand-in, to drive with <see cref="CompleteSignOutAsync"/>.</returns>
    public static ProtectedPageStandIn Render(BunitContext context, BunitNavigationManager navigation, Action flipToAnonymous)
    {
        var page = context.Render<CascadingAuthenticationState>(state => state.AddChildContent<AuthorizeView>(view => view
            .Add(v => v.Authorized, _ => builder => builder.AddContent(0, "Protected page"))
            .Add(v => v.NotAuthorized, _ => builder =>
            {
                builder.OpenComponent<RedirectToLogin>(0);
                builder.CloseComponent();
            })));
        return new ProtectedPageStandIn(page, navigation, flipToAnonymous);
    }

    /// <summary>
    /// The sign-out as the component sees it: records where the navigation history stood, turns the
    /// user anonymous, and stays open until <see cref="CompleteSignOutAsync"/> lets it finish.
    /// </summary>
    /// <returns>A task that completes when the test releases the sign-out.</returns>
    public Task SignOutInFlightAsync()
    {
        _navigationsBefore = _navigation.History.Count;
        _flipToAnonymous();
        return _signOut.Task;
    }

    /// <summary>
    /// Waits for the protected page to re-render into the redirect, lets the sign-out finish, and
    /// returns every navigation issued from the start of the sign-out, oldest first.
    /// </summary>
    /// <param name="destination">The destination the caller navigates to once the sign-out returns.</param>
    /// <returns>The navigations since the sign-out started, oldest first.</returns>
    public async Task<IReadOnlyList<NavigationHistory>> CompleteSignOutAsync(string destination)
    {
        await _page.WaitForAssertionAsync(() => _page.FindComponents<RedirectToLogin>().Should().ContainSingle());

        _signOut.SetResult();

        await _page.WaitForAssertionAsync(() => _navigation.History.Select(h => h.Uri).Should().Contain(destination));

        // History is newest first.
        return [.. _navigation.History.Take(_navigation.History.Count - _navigationsBefore).Reverse()];
    }
}
