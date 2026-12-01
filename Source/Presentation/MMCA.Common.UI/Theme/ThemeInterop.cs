using MMCA.Common.UI.Common;

namespace MMCA.Common.UI.Theme;

/// <summary>
/// The guard the theme components' best-effort JS interop calls share: the root layout and the
/// toggle must never let a JS failure escape a component lifecycle and kill the circuit.
/// </summary>
internal static class ThemeInterop
{
    /// <summary>Runs one best-effort interop call.</summary>
    /// <param name="call">The interop call.</param>
    /// <returns>
    /// <see langword="false"/> when it failed in any way <see cref="JsInteropFailure.IsUnavailable"/>
    /// names: the asset is missing or the call failed in the browser, the circuit was torn down
    /// mid-call, interop is unavailable on this renderer, or the call outlived the JS interop timeout.
    /// </returns>
    internal static async Task<bool> TryAsync(Func<Task> call)
    {
        try
        {
            await call();
            return true;
        }
        catch (Exception ex) when (JsInteropFailure.IsUnavailable(ex))
        {
            return false;
        }
    }
}
