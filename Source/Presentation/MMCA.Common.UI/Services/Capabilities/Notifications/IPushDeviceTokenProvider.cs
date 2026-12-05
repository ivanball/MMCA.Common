namespace MMCA.Common.UI.Services.Capabilities.Notifications;

/// <summary>
/// Supplies the platform push handle for THIS device (ADR-044). Apps plug in their credentialed
/// implementation (Firebase messaging token on Android, APNs device token on iOS); the default
/// returns <see langword="null"/>, which keeps the whole registration pipeline inert until real
/// push credentials exist. Implementations never throw.
/// <para>
/// The two members split the interactive step from the non-interactive one so the registration
/// lock never waits on a person: the registration service calls <see cref="RequestPermissionAsync"/>
/// OUTSIDE its lock with no time bound (a dialog the user is still reading must not be cut off), and
/// <see cref="GetTokenAsync"/> inside it, which implementations bound with their own timeout.
/// </para>
/// </summary>
public interface IPushDeviceTokenProvider
{
    /// <summary>
    /// Asks the platform for notification permission when the provider is enabled and needs it.
    /// Interactive (it may show a system dialog), so deliberately not time-bounded; a denial does not
    /// block registration. Never throws.
    /// </summary>
    Task RequestPermissionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The current platform token, or <see langword="null"/> when unavailable. Non-interactive and
    /// bounded: an implementation that waits on the platform gives up after its own timeout.
    /// </summary>
    Task<PushDeviceToken?> GetTokenAsync(CancellationToken cancellationToken = default);
}

/// <summary>A platform push handle.</summary>
/// <param name="Platform">The wire platform value: <c>fcmv1</c> or <c>apns</c>.</param>
/// <param name="Token">The FCM registration token / APNs device token.</param>
public sealed record PushDeviceToken(string Platform, string Token);
