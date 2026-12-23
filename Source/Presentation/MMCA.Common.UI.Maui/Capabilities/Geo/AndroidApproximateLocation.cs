#if ANDROID
using Android.Locations;
using Android.OS;
using AndroidX.Core.Content;
using AndroidX.Core.Location;
using AndroidX.Core.Util;
using AndroidLocation = Android.Locations.Location;

namespace MMCA.Common.UI.Maui.Capabilities.Geo;

/// <summary>
/// Position reads for Android's "Approximate" grant, over the system <c>LocationManager</c>.
/// <para>
/// <c>Geolocation.Default</c> cannot serve that grant: each of its reads first requests the coarse AND
/// fine permissions, so the user is asked again to change to precise. Nothing in this class requests a
/// permission. Android coarsens the positions itself.
/// </para>
/// </summary>
internal static class AndroidApproximateLocation
{
    /// <summary>
    /// The providers a current read may use. The others Android can list ("passive", vendor databases)
    /// never measure a position of their own.
    /// </summary>
    private static readonly string[] MeasuringProviders = ["fused", "network", "gps"];

    /// <summary>Returns the newest last known position any enabled provider holds.</summary>
    /// <returns>The position, or <see langword="null"/> when no provider has one.</returns>
    public static AndroidLocation? GetLastKnown()
    {
        if (GetManager() is not { } manager)
        {
            return null;
        }

        return manager.GetProviders(enabledOnly: true)
            .Select(provider => GetLastKnown(manager, provider))
            .Where(static location => location is not null)
            .MaxBy(static location => location!.Time);
    }

    /// <summary>
    /// Asks every enabled provider for its current position and returns the first answer.
    /// </summary>
    /// <param name="timeLimit">How long to wait for an answer.</param>
    /// <param name="cancellationToken">Ends the wait early.</param>
    /// <returns>
    /// The position, or <see langword="null"/> when location services are off, no provider answers in
    /// time, or the read is cancelled (the platform library's read answers a cancellation the same way).
    /// </returns>
    public static async Task<AndroidLocation?> GetCurrentAsync(TimeSpan timeLimit, CancellationToken cancellationToken)
    {
        if (GetManager() is not { } manager
            || ContextCompat.GetMainExecutor(global::Android.App.Application.Context) is not { } executor)
        {
            return null;
        }

        List<CancellationSignal> signals = [];
        List<LocationConsumer> consumers = [];
        try
        {
            foreach (var provider in manager.GetProviders(enabledOnly: true).Intersect(MeasuringProviders, StringComparer.Ordinal))
            {
                signals.Add(new CancellationSignal());
                consumers.Add(new LocationConsumer());
                RequestCurrent(manager, provider, signals[^1], executor, consumers[^1]);
            }

            return await FirstPositionAsync(consumers.Select(static consumer => consumer.Answer))
                .WaitAsync(timeLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or System.OperationCanceledException)
        {
            return null;
        }
        finally
        {
            // Turns off the providers that are still measuring. The consumers are left to the GC:
            // Android may call one just after its cancellation.
            foreach (var signal in signals)
            {
                signal.Cancel();
                signal.Dispose();
            }
        }
    }

    private static async Task<AndroidLocation?> FirstPositionAsync(IEnumerable<Task<AndroidLocation?>> answers)
    {
        await foreach (var answer in Task.WhenEach(answers).ConfigureAwait(false))
        {
            if (await answer.ConfigureAwait(false) is { } position)
            {
                return position;
            }
        }

        return null;
    }

    private static LocationManager? GetManager() =>
        global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.LocationService) as LocationManager;

    private static AndroidLocation? GetLastKnown(LocationManager manager, string provider)
    {
        try
        {
            return manager.GetLastKnownLocation(provider);
        }
        catch (Java.Lang.RuntimeException)
        {
            // Older Android versions refuse the gps and passive providers to a coarse-only app
            // (SecurityException): the other providers still count.
            return null;
        }
    }

    private static void RequestCurrent(
        LocationManager manager,
        string provider,
        CancellationSignal signal,
        Java.Util.Concurrent.IExecutor executor,
        LocationConsumer consumer)
    {
        try
        {
            LocationManagerCompat.GetCurrentLocation(manager, provider, signal, executor, consumer);
        }
        catch (Java.Lang.RuntimeException)
        {
            // The provider is refused to a coarse-only app or went away: the other providers still count.
            consumer.Accept(null);
        }
    }

    /// <summary>Receives one provider's answer; Android passes <see langword="null"/> when it has no position.</summary>
    private sealed class LocationConsumer : Java.Lang.Object, IConsumer
    {
        private readonly TaskCompletionSource<AndroidLocation?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AndroidLocation?> Answer => _answer.Task;

        public void Accept(Java.Lang.Object? t) => _answer.TrySetResult(t as AndroidLocation);
    }
}
#endif
