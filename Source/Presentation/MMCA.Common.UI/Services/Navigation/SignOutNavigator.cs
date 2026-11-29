using Microsoft.AspNetCore.Components;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Services.Auth;

namespace MMCA.Common.UI.Services.Navigation;

/// <summary>
/// Signs this device out and then lands the browser on a page the caller chooses, with exactly one
/// navigation. Use it in place of <see cref="IAuthUIService.LogoutAsync"/> followed by a forced
/// <see cref="NavigationManager.NavigateTo(string, bool, bool)"/>, which races: the sign-out flips the
/// auth state, an <c>[Authorize]</c> page re-renders into <c>RedirectToLogin</c>, and that component's
/// own forced navigation to <c>/login?returnUrl=...</c> reaches the browser first, so the caller's
/// destination is lost (Store run 6 D1: "Delete my account" landed on the login page offering to sign
/// back in to the deleted account's profile).
/// <para>
/// While a sign-out started here is in flight, <c>RedirectToLogin</c> stands down, and this navigator
/// then issues the one forced navigation to the destination. The claim is never released on success:
/// the forced load discards this scope (the circuit on Server, the runtime on WebAssembly, the page
/// context on a hybrid head), and a redirect rendered after the navigation must still stand down. If
/// the sign-out throws, the claim is released, so an ordinary redirect still works, and the exception
/// reaches the caller.
/// </para>
/// <para>
/// Registered scoped by <c>AddUIShared</c>. A bUnit test of a component that injects it registers it
/// over the test's own <see cref="IAuthUIService"/> double (<c>Services.AddScoped&lt;SignOutNavigator&gt;()</c>).
/// </para>
/// </summary>
/// <param name="authService">The sign-out to run.</param>
/// <param name="navigation">The navigation manager the destination is reached through.</param>
public sealed class SignOutNavigator(IAuthUIService authService, NavigationManager navigation)
{
    /// <summary>
    /// Whether a sign-out started here has claimed the next navigation. Read by
    /// <c>RedirectToLogin</c>, which navigates nowhere while this is <see langword="true"/>.
    /// </summary>
    internal bool IsSigningOut { get; private set; }

    /// <summary>
    /// Signs this device out (<see cref="IAuthUIService.LogoutAsync"/>) and then force-loads
    /// <paramref name="destination"/>, the only navigation the sign-out produces.
    /// </summary>
    /// <param name="destination">
    /// The base-relative page to land on, for example <c>"/"</c>. Anything that is not a safe local
    /// path (see <see cref="ReturnUrlProtector"/>) lands on <c>"/"</c> instead.
    /// </param>
    /// <returns>A task that completes once the navigation has been issued.</returns>
    public Task SignOutAsync(string destination) =>
        SignOutAsync(
            async () =>
            {
                await authService.LogoutAsync();
                return Result.Success();
            },
            destination);

    /// <summary>
    /// Runs a sign-out that can be refused (the account-wide revoke behind "Sign out everywhere")
    /// with the same claim on the next navigation, held for the whole round trip. On success it
    /// force-loads <paramref name="destination"/>, the only navigation the sign-out produces. On a
    /// failure, or an exception, the sign-out did not happen and the session stays: the claim is
    /// released, nothing navigates, and the caller reports the failure as before.
    /// </summary>
    /// <param name="signOut">The sign-out to run, answering whether it ended the session.</param>
    /// <param name="destination">
    /// The base-relative page to land on. Anything that is not a safe local path (see
    /// <see cref="ReturnUrlProtector"/>) lands on <c>"/"</c> instead.
    /// </param>
    /// <returns>The sign-out's own result, once the navigation (if any) has been issued.</returns>
    internal async Task<Result> SignOutAsync(Func<Task<Result>> signOut, string destination)
    {
        var target = ReturnUrlProtector.Sanitize(destination, "/");

        IsSigningOut = true;
        Result result;
        try
        {
            result = await signOut();
        }
        catch
        {
            IsSigningOut = false;
            throw;
        }

        if (result.IsFailure)
        {
            IsSigningOut = false;
            return result;
        }

        navigation.NavigateTo(target, forceLoad: true);
        return result;
    }
}
