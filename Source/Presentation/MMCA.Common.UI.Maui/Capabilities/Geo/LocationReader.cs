using MMCA.Common.UI.Services.Capabilities.Geo;

namespace MMCA.Common.UI.Maui.Capabilities.Geo;

/// <summary>
/// The decisions behind <c>MauiGeolocationService</c>: when to ask for the permission, which
/// platform read serves the grant, and that every failure answers <see langword="null"/>.
/// <para>
/// Uses no MAUI API, so the test project compiles this file as source (<c>LocationReaderTests</c>).
/// </para>
/// </summary>
/// <param name="platform">The platform calls.</param>
internal sealed class LocationReader(ILocationPlatform platform)
{
    private static readonly TimeSpan LastKnownFreshness = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether the user answered the permission question with a refusal while the app runs. It stops the
    /// question only: the current grant is still read every time, so one given in the device settings counts.
    /// </summary>
    private bool _wasRefused;

    /// <summary>
    /// Returns the last known position when fresh enough, otherwise one current-position read.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The position, or <see langword="null"/> on refusal, timeout or any platform failure.</returns>
    public async Task<GeoPoint?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var grant = await platform.CheckGrantAsync().ConfigureAwait(false);
            if (grant is LocationGrant.None && !_wasRefused)
            {
                grant = await platform.RequestGrantAsync().ConfigureAwait(false);
                _wasRefused = grant is LocationGrant.None;
            }

            if (grant is LocationGrant.None)
            {
                return null;
            }

            // An approximate grant is a final answer: the reads for the full grant would ask for more.
            var isApproximate = grant is LocationGrant.Approximate;
            var lastKnown = await (isApproximate
                ? platform.GetLastKnownApproximateAsync()
                : platform.GetLastKnownAsync()).ConfigureAwait(false);
            if (lastKnown is not null && IsFresh(lastKnown))
            {
                return lastKnown.Point;
            }

            var current = await (isApproximate
                ? platform.GetCurrentApproximateAsync(cancellationToken)
                : platform.GetCurrentAsync(cancellationToken)).ConfigureAwait(false);
            return current?.Point;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unsupported, location services off, permission refused, or any other platform
            // failure: the contract answers null and the caller omits the proximity hint.
            return null;
        }
    }

    private static bool IsFresh(LocationFix fix) =>
        fix.Timestamp >= DateTimeOffset.UtcNow - LastKnownFreshness;
}
