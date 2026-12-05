using MMCA.Common.UI.Services.Capabilities.DeviceStatus;

namespace MMCA.Common.UI.Maui.Capabilities.DeviceStatus;

/// <summary>
/// MAUI <see cref="IHapticFeedbackService"/> over <c>HapticFeedback.Default</c> and
/// <c>Vibration.Default</c>. Haptics are decoration: every failure (Windows has no haptics,
/// vibration may be disabled by the OS) is swallowed. Android needs the <c>VIBRATE</c>
/// permission for <see cref="Vibrate"/>.
/// </summary>
public sealed class MauiHapticFeedbackService : IHapticFeedbackService
{
    /// <inheritdoc />
    public bool IsSupported => !OperatingSystem.IsWindows();

    /// <inheritdoc />
    public void Click() => Perform(HapticFeedbackType.Click);

    /// <inheritdoc />
    public void LongPress() => Perform(HapticFeedbackType.LongPress);

    /// <inheritdoc />
    public void Vibrate(TimeSpan duration)
    {
        try
        {
            Vibration.Default.Vibrate(duration);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No vibration motor, VIBRATE missing from the host manifest, or any other platform
            // fault: decoration only, so every failure is swallowed as the summary promises.
        }
    }

    private static void Perform(HapticFeedbackType type)
    {
        try
        {
            HapticFeedback.Default.Perform(type);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No haptics on this platform, feedback blocked, or any other platform fault:
            // decoration only.
        }
    }
}
