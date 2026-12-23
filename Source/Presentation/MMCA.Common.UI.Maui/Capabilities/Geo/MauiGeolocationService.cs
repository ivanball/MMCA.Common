using MMCA.Common.UI.Services.Capabilities.Geo;

namespace MMCA.Common.UI.Maui.Capabilities.Geo;

/// <summary>
/// MAUI <see cref="IGeolocationService"/> over <c>Geolocation.Default</c> with a soft
/// when-in-use permission flow: the platform prompt appears at most once per install, and
/// denial, disabled location services, timeouts, and platform errors all yield
/// <see langword="null"/> — callers omit the proximity hint, nothing breaks.
/// The decisions live in <see cref="LocationReader"/>, the platform calls in <see cref="MauiLocationPlatform"/>.
/// </summary>
public sealed class MauiGeolocationService : IGeolocationService
{
    private readonly LocationReader _reader = new(new MauiLocationPlatform());

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <inheritdoc />
    public Task<GeoPoint?> GetCurrentOrLastKnownAsync(CancellationToken cancellationToken = default) =>
        _reader.ReadAsync(cancellationToken);
}
