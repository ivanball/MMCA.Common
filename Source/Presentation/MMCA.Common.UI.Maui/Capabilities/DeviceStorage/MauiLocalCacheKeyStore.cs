namespace MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

/// <summary>
/// <see cref="ILocalCacheKeyStore"/> over <see cref="SecureStorage"/> (Android Keystore, iOS Keychain,
/// Windows DPAPI). Every call is guarded the way <c>MauiSecureTokenStore</c> guards the tokens: the OS
/// invalidates secure entries on its own schedule, and the raw API then throws a platform exception, so
/// an unreadable key reads as no key (the store then starts over with a new key and an empty cache).
/// </summary>
internal sealed class MauiLocalCacheKeyStore : ILocalCacheKeyStore
{
    private const string StorageKey = "mmca_local_cache_key";

    /// <inheritdoc />
    public async Task<byte[]?> ReadAsync()
    {
        try
        {
            var stored = await SecureStorage.Default.GetAsync(StorageKey);
            return string.IsNullOrEmpty(stored) ? null : Convert.FromBase64String(stored);
        }
#pragma warning disable CA1031 // Do not catch general exception types - the platform exception type differs per OS and none of them are recoverable here
        catch
#pragma warning restore CA1031
        {
            Remove();
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> WriteAsync(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);

        try
        {
            await SecureStorage.Default.SetAsync(StorageKey, Convert.ToBase64String(key));
            return true;
        }
#pragma warning disable CA1031 // Do not catch general exception types - see ReadAsync; the caller treats a refused key as "do not cache"
        catch
#pragma warning restore CA1031
        {
            Remove();
            return false;
        }
    }

    /// <inheritdoc />
    public Task DeleteAsync()
    {
        Remove();
        return Task.CompletedTask;
    }

    private static void Remove()
    {
        try
        {
            SecureStorage.Default.Remove(StorageKey);
        }
#pragma warning disable CA1031 // Do not catch general exception types - see ReadAsync
        catch
#pragma warning restore CA1031
        {
            // An entry that can be neither read nor deleted is overwritten by the next write.
        }
    }
}
