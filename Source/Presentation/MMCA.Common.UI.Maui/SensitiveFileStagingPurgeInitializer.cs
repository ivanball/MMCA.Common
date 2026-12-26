using MMCA.Common.UI.Maui.Capabilities.Files;

namespace MMCA.Common.UI.Maui;

/// <summary>
/// Runs when the MAUI app is built: purges the head's <see cref="SensitiveFileStagingFolder"/>, so a
/// sensitive file a previous session staged for the share sheet (the personal-data export) does not
/// outlive that session when no later export purged it. Registered with the folder by
/// <c>AddMauiDeviceCapabilities</c>; best effort, like the purge itself.
/// </summary>
public sealed class SensitiveFileStagingPurgeInitializer : IMauiInitializeService
{
    /// <inheritdoc />
    public void Initialize(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Not awaited: the app start does not wait for the delete, and a file staged meanwhile does.
        _ = services.GetService<SensitiveFileStagingFolder>()?.PurgeInBackgroundAsync();
    }
}
