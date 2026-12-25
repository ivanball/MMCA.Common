using MMCA.Common.UI.Services.Auth.Transitions;

namespace MMCA.Common.UI.Maui.Capabilities.Files;

/// <summary>
/// Purges the head's <see cref="SensitiveFileStagingFolder"/> on every identity transition (sign-in,
/// sign-out, a session ended on the server), so a file the previous account staged for the share
/// sheet (the personal-data export, a calendar file, a report) is gone before whoever signs in next on
/// this device. The app-start purge alone left it in place for as long as the process stayed alive,
/// the normal case on a phone. Registered with the folder by <c>AddMauiDeviceCapabilities</c>; best
/// effort, like the purge itself, and safe from any thread: the delete does not hold the caller's, which is
/// the UI thread on sign-in and sign-out.
/// </summary>
/// <param name="stagingFolder">The head's dedicated staging folder.</param>
public sealed class SensitiveFileStagingTransitionParticipant(SensitiveFileStagingFolder stagingFolder)
    : IIdentityTransitionParticipant
{
    /// <inheritdoc />
    public Task OnIdentityTransitionAsync(IdentityTransition transition, CancellationToken cancellationToken) =>
        stagingFolder.PurgeInBackgroundAsync();
}
