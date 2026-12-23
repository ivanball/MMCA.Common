using MMCA.Common.UI.Services.Capabilities.Geo;

namespace MMCA.Common.UI.Maui.Capabilities.Geo;

/// <summary>
/// <see cref="ILocationPlatform"/> over <c>Permissions</c> and <c>Geolocation.Default</c>, and over
/// <c>AndroidApproximateLocation</c> for Android's approximate grant.
/// </summary>
internal sealed class MauiLocationPlatform : ILocationPlatform
{
    private static readonly TimeSpan CurrentFixTimeout = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public async Task<LocationGrant> CheckGrantAsync()
    {
        var status = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>().ConfigureAwait(false);
#if ANDROID
        // Android 12+ "Approximate only" grants coarse and denies fine, and the composite
        // LocationWhenInUse check reports that as Denied. Probe coarse alone so an existing
        // approximate grant is honored without re-showing the precise-upgrade prompt on
        // every read.
        if (status != PermissionStatus.Granted
            && await Permissions.CheckStatusAsync<CoarseLocationOnly>().ConfigureAwait(false) == PermissionStatus.Granted)
        {
            status = PermissionStatus.Restricted;
        }
#endif
        return ToGrant(status);
    }

    /// <inheritdoc />
    public async Task<LocationGrant> RequestGrantAsync() =>
        ToGrant(await MainThread.InvokeOnMainThreadAsync(
            static () => Permissions.RequestAsync<Permissions.LocationWhenInUse>()).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<LocationFix?> GetLastKnownAsync() =>
        ToFix(await Geolocation.Default.GetLastKnownLocationAsync().ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<LocationFix?> GetCurrentAsync(CancellationToken cancellationToken)
    {
        var request = new GeolocationRequest(GeolocationAccuracy.Medium, CurrentFixTimeout);
        return ToFix(await Geolocation.Default.GetLocationAsync(request, cancellationToken).ConfigureAwait(false));
    }

#if ANDROID
    /// <inheritdoc />
    public Task<LocationFix?> GetLastKnownApproximateAsync() =>
        Task.FromResult(ToFix(AndroidApproximateLocation.GetLastKnown()));

    /// <inheritdoc />
    public async Task<LocationFix?> GetCurrentApproximateAsync(CancellationToken cancellationToken) =>
        ToFix(await AndroidApproximateLocation.GetCurrentAsync(CurrentFixTimeout, cancellationToken).ConfigureAwait(false));
#else
    // The approximate-or-precise choice is Android's: elsewhere the library reads ask for nothing more
    // than the grant they were given.
    /// <inheritdoc />
    public Task<LocationFix?> GetLastKnownApproximateAsync() => GetLastKnownAsync();

    /// <inheritdoc />
    public Task<LocationFix?> GetCurrentApproximateAsync(CancellationToken cancellationToken) => GetCurrentAsync(cancellationToken);
#endif

    // Restricted is a partial grant (Android approximate-only: RequestAsync counts one of the two
    // runtime permissions granted), not a refusal.
    private static LocationGrant ToGrant(PermissionStatus status) => status switch
    {
        PermissionStatus.Granted => LocationGrant.Full,
        PermissionStatus.Restricted => LocationGrant.Approximate,
        PermissionStatus.Unknown or PermissionStatus.Denied or PermissionStatus.Disabled or PermissionStatus.Limited => LocationGrant.None,
        _ => LocationGrant.None,
    };

    private static LocationFix? ToFix(Location? location) =>
        location is null ? null : new LocationFix(new GeoPoint(location.Latitude, location.Longitude), location.Timestamp);

#if ANDROID
    private static LocationFix? ToFix(global::Android.Locations.Location? location) =>
        location is null
            ? null
            : new LocationFix(
                new GeoPoint(location.Latitude, location.Longitude),
                DateTimeOffset.FromUnixTimeMilliseconds(location.Time));

    /// <summary>
    /// Coarse-only status probe. MAUI's <c>LocationWhenInUse</c> lists BOTH coarse and fine as
    /// required, so its <c>CheckStatusAsync</c> can never say Granted for an approximate-only
    /// grant; this subclass asks about coarse alone.
    /// </summary>
    private sealed class CoarseLocationOnly : Permissions.BasePlatformPermission
    {
        public override (string, bool)[] RequiredPermissions =>
            [(global::Android.Manifest.Permission.AccessCoarseLocation, true)];
    }
#endif
}
