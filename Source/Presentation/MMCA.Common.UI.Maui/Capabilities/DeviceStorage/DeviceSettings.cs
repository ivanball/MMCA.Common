using Microsoft.Extensions.Logging;

namespace MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

/// <summary>Writes to <c>Preferences.Default</c> through <see cref="BestEffortSave"/>, with the running app's logger.</summary>
internal static class DeviceSettings
{
    /// <summary>Saves a value.</summary>
    /// <param name="key">The full key.</param>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when it was saved.</returns>
    public static bool TrySet(string key, string value) =>
        BestEffortSave.Try(key, () => Preferences.Default.Set(key, value), Logger());

    /// <summary>Removes a value.</summary>
    /// <param name="key">The full key.</param>
    /// <returns><see langword="true"/> when it is gone.</returns>
    public static bool TryRemove(string key) =>
        BestEffortSave.Try(key, () => Preferences.Default.Remove(key), Logger());

    // The language and theme stores are static and run before and outside dependency injection.
    private static ILogger? Logger() =>
        IPlatformApplication.Current?.Services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(DeviceSettings).FullName!);
}
