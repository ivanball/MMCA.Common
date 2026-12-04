namespace MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

/// <summary>
/// Holds the key <see cref="MauiLocalCacheStore"/> encrypts its documents with, outside the cache
/// folder. The MAUI registration backs it with the platform secure storage
/// (<c>MauiLocalCacheKeyStore</c>); the key never touches the cache folder or a backup of it.
/// <para>
/// Uses no MAUI API, so the test project compiles this file as source alongside the store.
/// </para>
/// </summary>
internal interface ILocalCacheKeyStore
{
    /// <summary>Reads the stored key.</summary>
    /// <returns>The key, or <see langword="null"/> when none is stored or the stored one is unreadable.</returns>
    Task<byte[]?> ReadAsync();

    /// <summary>Stores <paramref name="key"/>, replacing any previous key.</summary>
    /// <param name="key">The key to keep.</param>
    /// <returns><see langword="true"/> when the key was stored; <see langword="false"/> when the platform refused it.</returns>
    Task<bool> WriteAsync(byte[] key);

    /// <summary>Deletes the stored key. Best effort: a key that cannot be deleted is already unreadable.</summary>
    Task DeleteAsync();
}
