using System.Globalization;
using Microsoft.AspNetCore.Components;
using MMCA.Common.UI.Services.Culture;
using MMCA.Common.UI.Services.Preferences;
using MMCA.Common.UI.Theme;

namespace MMCA.Common.UI.Pages.Auth.Completion;

/// <summary>
/// Leaves a sign-in page once the sign-in succeeded, whichever page completed it: applies the user's
/// stored theme and language (ADR-027/028) so both follow them across devices, then lands on the
/// destination with a full page load, so every component re-reads the new auth state.
/// </summary>
/// <remarks>
/// Preferences are best effort. The tokens are already stored by the time this runs, so a failed read
/// or a theme the browser cannot store is swallowed: reporting it would tell a signed-in user that the
/// sign-in failed. It runs only on a
/// completed sign-in, which is what keeps it free of redirect loops.
/// </remarks>
internal sealed class PostSignInNavigator(
    IUserPreferenceReader preferenceReader,
    ICultureApplier cultureApplier,
    ThemeService themeService,
    NavigationManager navigation)
{
    /// <summary>Applies the stored preferences and lands on <paramref name="destination"/>. Terminal: the caller navigates no further.</summary>
    /// <param name="destination">The app-relative address the page lands a signed-in user on, already sanitized.</param>
    public async Task NavigateAsync(string destination)
    {
        var preferences = await ReadAsync();

        if (preferences.Theme is not null)
        {
            var isDark = string.Equals(preferences.Theme, "dark", StringComparison.OrdinalIgnoreCase);
            await ThemeInterop.TryAsync(() => themeService.SetDarkModeAsync(isDark));
        }

        if (preferences.Culture is not null
            && !string.Equals(preferences.Culture, CultureInfo.CurrentUICulture.Name, StringComparison.OrdinalIgnoreCase))
        {
            // The applier owns both the switch and landing on the destination: the web head round-trips
            // /culture/set to write the cookie, a MAUI head switches the process culture in place and
            // reloads the WebView (ADR-027).
            await cultureApplier.ApplyAsync(preferences.Culture, destination);
            return;
        }

        // Replaced, so Back from the first signed-in page does not show the sign-in form again.
        navigation.NavigateTo(destination, forceLoad: true, replace: true);
    }

    private async Task<UserPreferences> ReadAsync()
    {
        try
        {
            return await preferenceReader.GetAsync() ?? new UserPreferences(null, null);
        }
#pragma warning disable CA1031 // Preferences are best effort: no failure to read them may undo or misreport a completed sign-in
        catch (Exception)
#pragma warning restore CA1031
        {
            return new UserPreferences(null, null);
        }
    }
}
