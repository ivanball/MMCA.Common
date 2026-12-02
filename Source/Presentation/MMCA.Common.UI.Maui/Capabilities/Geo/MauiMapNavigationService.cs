using MMCA.Common.UI.Services.Capabilities.Geo;

namespace MMCA.Common.UI.Maui.Capabilities.Geo;

/// <summary>
/// MAUI <see cref="IMapNavigationService"/>: launches the platform maps app with an
/// address query via <c>Launcher</c> URIs (<c>geo:</c> on Android, Apple Maps on iOS/Mac,
/// Bing Maps on Windows), labeled where the platform supports it (see <c>MapLaunchUris</c>).
/// Address-only by design: no geocoding, no location permission.
/// Android hosts need a <c>geo</c> intent entry in the manifest <c>&lt;queries&gt;</c> block.
/// </summary>
public sealed class MauiMapNavigationService : IMapNavigationService
{
    /// <inheritdoc />
    public async Task<bool> OpenAddressAsync(string address, string? label, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);

        var uri = BuildPlatformUri(address, label);

        try
        {
            return await Launcher.Default.TryOpenAsync(uri).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No maps handler, an unsupported platform or any other launcher failure: the contract
            // reports false so the caller can fall back, as MauiShareService does.
            return false;
        }
    }

    private static Uri BuildPlatformUri(string address, string? label)
    {
        if (OperatingSystem.IsAndroid())
        {
            return MapLaunchUris.ForAndroid(address, label);
        }

        if (OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
        {
            return MapLaunchUris.ForApple(address, label);
        }

        return MapLaunchUris.ForWindows(address);
    }
}
