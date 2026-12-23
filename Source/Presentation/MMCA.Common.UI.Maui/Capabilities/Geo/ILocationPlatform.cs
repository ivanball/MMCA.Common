using MMCA.Common.UI.Services.Capabilities.Geo;

namespace MMCA.Common.UI.Maui.Capabilities.Geo;

/// <summary>What the user lets the app know about the device's position.</summary>
internal enum LocationGrant
{
    /// <summary>Not granted: never asked, or refused.</summary>
    None = 0,

    /// <summary>A partial grant, such as Android's "Approximate" location.</summary>
    Approximate = 1,

    /// <summary>The full (precise) grant.</summary>
    Full = 2,
}

/// <summary>A position and when the device measured it.</summary>
/// <param name="Point">The coordinates.</param>
/// <param name="Timestamp">When the position was measured.</param>
internal sealed record LocationFix(GeoPoint Point, DateTimeOffset Timestamp);

/// <summary>
/// The platform calls <see cref="LocationReader"/> decides between. The MAUI registration backs it with
/// <c>MauiLocationPlatform</c>.
/// <para>
/// Uses no MAUI API, so the test project compiles this file as source alongside the reader.
/// </para>
/// </summary>
internal interface ILocationPlatform
{
    /// <summary>Reads the current grant without asking the user anything.</summary>
    /// <returns>The grant.</returns>
    Task<LocationGrant> CheckGrantAsync();

    /// <summary>Asks the user for the location permission and returns the resulting grant.</summary>
    /// <returns>The grant after the user's answer.</returns>
    Task<LocationGrant> RequestGrantAsync();

    /// <summary>
    /// Reads the last known position through the platform library. The library requests the full
    /// permission itself first: anything less than <see cref="LocationGrant.Full"/> shows the system
    /// prompt again on the main thread and throws off it.
    /// </summary>
    /// <returns>The last known position, or <see langword="null"/>.</returns>
    Task<LocationFix?> GetLastKnownAsync();

    /// <summary>Reads the current position through the platform library, with the same permission request as <see cref="GetLastKnownAsync"/>.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The current position, or <see langword="null"/>.</returns>
    Task<LocationFix?> GetCurrentAsync(CancellationToken cancellationToken);

    /// <summary>Reads the last known position under an approximate grant, never asking the user anything.</summary>
    /// <returns>The last known position, or <see langword="null"/>.</returns>
    Task<LocationFix?> GetLastKnownApproximateAsync();

    /// <summary>Reads the current position under an approximate grant, never asking the user anything.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The current position, or <see langword="null"/>.</returns>
    Task<LocationFix?> GetCurrentApproximateAsync(CancellationToken cancellationToken);
}
