using MMCA.Common.UI.Services.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Services.Auth.Transitions;

/// <summary>
/// The framework's own participant: wipes the device-local document cache
/// (<see cref="ILocalCacheStore.ClearAsync"/>) on every identity transition. Offline snapshots are
/// written in plaintext, survive process restarts, and are keyed by surface rather than by user, so
/// leaving them behind would show the previous account's rows to whoever signs in next on this device
/// the first time the network is unavailable. The session-ended path matters as much as sign-out: a
/// session revoked from another device never reaches a local sign-out.
/// </summary>
/// <param name="localCache">The device-local document cache.</param>
internal sealed class LocalCacheIdentityTransitionParticipant(ILocalCacheStore localCache) : IIdentityTransitionParticipant
{
    /// <inheritdoc />
    public async Task OnIdentityTransitionAsync(IdentityTransition transition, CancellationToken cancellationToken)
    {
        try
        {
            await localCache.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (SSR prerender / disconnected circuit): nothing was readable
            // from this scope either, and a store that cannot be reached must not strand the user.
        }
    }
}
