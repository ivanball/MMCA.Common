using System.Text.Json;
using MMCA.Common.UI.Maui.Capabilities.Auth;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

/// <summary>
/// MAUI <see cref="IDevicePreferences"/> over <c>Preferences.Default</c>. Values are stored
/// JSON-encoded under a shared prefix, mirroring the browser implementation, so the same
/// key/value semantics hold on every head. Never store secrets here — those belong in
/// <c>SecureStorage</c>.
/// </summary>
public sealed class MauiDevicePreferences : IDevicePreferences
{
    private const string KeyPrefix = "mmca.devicePrefs.";

    /// <inheritdoc />
    public Task<T> GetAsync<T>(string key, T fallback, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var raw = Preferences.Default.Get<string?>(KeyPrefix + key, null);
        if (raw is null)
        {
            return Task.FromResult(fallback);
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(raw);
            return Task.FromResult(value is null ? fallback : value);
        }
        catch (JsonException)
        {
            return Task.FromResult(fallback);
        }
    }

    /// <inheritdoc />
    public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        // The contract swallows a failed save. App lock then stays as it was, here and in the setting.
        if (DeviceSettings.TrySet(KeyPrefix + key, JsonSerializer.Serialize(value))
            && string.Equals(key, DevicePreferenceKeys.AppLockEnabled, StringComparison.Ordinal))
        {
            // Snapshot protection follows app lock from this write on, not from the next launch.
            AppSnapshotProtection.SetEnabled(value is true);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (DeviceSettings.TryRemove(KeyPrefix + key)
            && string.Equals(key, DevicePreferenceKeys.AppLockEnabled, StringComparison.Ordinal))
        {
            AppSnapshotProtection.SetEnabled(false);
        }

        return Task.CompletedTask;
    }
}
