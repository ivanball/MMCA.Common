namespace MMCA.Common.UI.Services.Capabilities.Geo;

/// <summary>
/// Builds the maps URI each head opens for <see cref="IMapNavigationService.OpenAddressAsync"/>, with
/// the label applied where the target supports one (G26-10). Shared by the browser service and the
/// MAUI head so the per-platform shapes are unit-tested in one place.
/// </summary>
/// <remarks>
/// These URIs ARE the per-platform maps integration points, fixed by each vendor rather than
/// environment-dependent, so S1075 (configurable paths) does not apply.
/// </remarks>
internal static class MapLaunchUris
{
#pragma warning disable S1075
    private const string GoogleMapsSearch = "https://www.google.com/maps/search/?api=1&query=";
    private const string AppleMaps = "https://maps.apple.com/";
    private const string AndroidGeo = "geo:0,0?q=";
    private const string BingMaps = "bingmaps:?q=";
#pragma warning restore S1075

    /// <summary>
    /// The Google Maps search URL the browser opens. The Maps URLs API has no label parameter, so a
    /// label is searched together with the address ("label, address"), which names the place the
    /// result card shows; a label the address already contains is not repeated.
    /// </summary>
    /// <param name="address">The street address.</param>
    /// <param name="label">The optional place label.</param>
    /// <returns>The absolute search URL.</returns>
    public static Uri ForBrowser(string address, string? label) =>
        new(GoogleMapsSearch + Uri.EscapeDataString(UsefulLabel(address, label) is { } name ? $"{name}, {address}" : address));

    /// <summary>
    /// The Android <c>geo:</c> intent URI: the address query with the label in parentheses, the
    /// form the platform maps app shows as the pin name.
    /// </summary>
    /// <param name="address">The street address.</param>
    /// <param name="label">The optional place label.</param>
    /// <returns>The <c>geo:</c> URI.</returns>
    public static Uri ForAndroid(string address, string? label) =>
        new(AndroidGeo + Uri.EscapeDataString(UsefulLabel(address, label) is { } name ? $"{address} ({name})" : address));

    /// <summary>
    /// The Apple Maps URL (iOS, Mac Catalyst). With a label the address goes in <c>address</c> and the
    /// label in <c>q</c>, which Apple Maps uses as the pin label when the location is given
    /// explicitly; without one the address is the query.
    /// </summary>
    /// <param name="address">The street address.</param>
    /// <param name="label">The optional place label.</param>
    /// <returns>The absolute Apple Maps URL.</returns>
    public static Uri ForApple(string address, string? label) =>
        UsefulLabel(address, label) is { } name
            ? new(AppleMaps + "?address=" + Uri.EscapeDataString(address) + "&q=" + Uri.EscapeDataString(name))
            : new(AppleMaps + "?q=" + Uri.EscapeDataString(address));

    /// <summary>
    /// The Windows <c>bingmaps:</c> URI. Its address search takes no label (a titled pin needs
    /// coordinates, which the address-only contract does not carry), so the label is not applied.
    /// </summary>
    /// <param name="address">The street address.</param>
    /// <returns>The <c>bingmaps:</c> URI.</returns>
    public static Uri ForWindows(string address) => new(BingMaps + Uri.EscapeDataString(address));

    private static string? UsefulLabel(string address, string? label)
    {
        var trimmed = label?.Trim();
        return string.IsNullOrEmpty(trimmed) || address.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }
}
