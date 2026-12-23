using AwesomeAssertions.Execution;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Pages.Auth.Completion;
using MMCA.Common.UI.Services.Culture;
using MMCA.Common.UI.Services.Navigation;
using MMCA.Common.UI.Services.Preferences;
using MMCA.Common.UI.Theme;

namespace MMCA.Common.UI.Tests;

/// <summary>
/// Repo-local base for MMCA.Common UI component tests. Inherits the shared
/// <see cref="BunitComponentTestBase"/> (MudBlazor services, loose JSInterop, auth test doubles,
/// and the MudBlazor provider + interaction helpers) from the <c>MMCA.Common.Testing.UI</c> package.
/// Kept as a thin repo-local extension point so Common-only service registrations can be added in one place.
/// </summary>
public abstract class BunitTestBase : BunitComponentTestBase
{
    // bUnit's WaitFor helpers AND every JSInterop call held open by a handler with no result yet give up
    // after DefaultWaitTimeout (1 s by default). On a loaded machine a test that deliberately holds a
    // call (ProbeListPageDeepLinkRestoreTests holds the sessionStorage hydrate while rows load) lost it
    // to that bound. Passing waits return as soon as they pass, so the larger bound only makes a real
    // failure report later. Static in bUnit, so it is set once here for every Common UI test.
    static BunitTestBase() => BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(5);

    protected BunitTestBase()
    {
        // NavMenu's mobile top-row renders ThemeToggle/CultureSwitcher unconditionally (the ADR-027/028
        // mobile-parity fix), and ThemeToggle injects the JS-backed ThemeService; bUnit's loose
        // JSInterop satisfies its calls. Registered here (not in the shared harness) because only
        // Common's own tests render the layout chrome; consumer bUnit tests render pages directly.
        Services.AddScoped<ThemeService>();

        // CultureSwitcher (same top-row) injects ICultureApplier, and Login injects it to apply the
        // signed-in user's stored culture. The production web default, so layout tests exercise the
        // real navigation; a test that cares about the call itself substitutes its own.
        Services.AddScoped<ICultureApplier, EndpointCultureApplier>();

        // Every sign-in page leaves through PostSignInNavigator, which reads the stored preferences first.
        // The default here is a user who stored none; a test about preferences registers its own reader.
        Services.AddSingleton<IUserPreferenceReader>(new NoStoredPreferences());
        Services.TryAddScoped<PostSignInNavigator>();

        // The not-found page's 403 re-execution question: the shared always-false default AddUIShared
        // registers. A test of the Access Denied branch registers its own detector (last wins).
        Services.AddSingleton<IForbiddenReExecutionDetector, NoForbiddenReExecutionDetector>();

        // The layout chrome, the terms and app-lock gates and the two-factor page sign out through
        // SignOutNavigator, which AddUIShared registers over the host's IAuthUIService. It resolves
        // the test's own IAuthUIService double when a component asks for it, so registration order
        // does not matter.
        Services.TryAddScoped<SignOutNavigator>();

        // The toast and confirm-dialog facades come from the shared harness (AddCommonUiFacades,
        // called by BunitComponentTestBase over the MudBlazor services it registers), so a component
        // test exercises the real Mud-backed path with no registration here. A test that asserts on
        // toasts (or answers a confirm) registers its own double: last registration wins.
    }

    /// <summary>
    /// Polls <paramref name="assertion"/> on the renderer's dispatcher until it holds, for up to about
    /// 3 s, and then lets its own failure through. Unlike bUnit's WaitForAssertion it does not wait for a
    /// render, so it suits state that moves without one: the page address, saved state, recorded calls.
    /// </summary>
    protected async Task EventuallyAsync(Action assertion)
    {
        for (var attempt = 0; attempt < 150; attempt++)
        {
            if (await Renderer.Dispatcher.InvokeAsync(() => Holds(assertion)))
            {
                return;
            }

            await Task.Delay(20, Xunit.TestContext.Current.CancellationToken);
        }

        await Renderer.Dispatcher.InvokeAsync(assertion);
    }

    private static bool Holds(Action assertion)
    {
        using var scope = new AssertionScope();
        assertion();
        return scope.Discard().Length == 0;
    }

    private sealed class NoStoredPreferences : IUserPreferenceReader
    {
        public Task<UserPreferences> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new UserPreferences(null, null));
    }
}
