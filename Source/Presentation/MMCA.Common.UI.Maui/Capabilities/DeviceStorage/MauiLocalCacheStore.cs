using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

/// <summary>
/// MAUI <see cref="ILocalCacheStore"/>: one encrypted JSON document per key in a dedicated folder (the
/// registration puts it at <see cref="FolderName"/> under a folder the platform keeps out of device
/// backups). All IO is best-effort: a failed write or an unreadable file reads as
/// <see langword="default"/>.
/// <para>
/// Every document is sealed with AES-256-GCM under a random key that lives in the platform secure
/// storage (<see cref="ILocalCacheKeyStore"/>), never in the cache folder, with the document's file
/// name as associated data so a document cannot be read back under another key's name. The key is
/// created on first use; when it has to be created, every file already in the folder was written
/// without it (plaintext from an earlier version, or a key the OS invalidated), so the folder is
/// emptied first. A document that fails to open is deleted and reads as <see langword="default"/>.
/// When no key can be kept, nothing is written: the cache never falls back to plaintext.
/// <see cref="ClearAsync"/> (what sign-out calls) deletes the folder and the key.
/// </para>
/// <para>
/// A write goes to a sibling temp file that then replaces the document in one rename, so a process
/// kill or a cancelled token mid-write leaves the previous document intact rather than a truncated
/// one. That matters because the offline write queue keeps every pending write in ONE document
/// here: a torn write would silently drop the whole queue.
/// </para>
/// <para>
/// Keys map to file names one to one (<see cref="ToFileName"/>), as the browser store keeps them
/// verbatim: two distinct keys never share a file, case-insensitive file systems included.
/// </para>
/// <para>
/// Uses no MAUI API, so the test project compiles this file as source.
/// </para>
/// </summary>
public sealed class MauiLocalCacheStore : ILocalCacheStore
{
    /// <summary>The folder name the MAUI registration places the documents in.</summary>
    public const string FolderName = "mmca-cache";

    private const string DocumentExtension = ".json";
    private const string TempExtension = ".tmp";

    // Sealed document layout: [format][nonce][tag][ciphertext]. The leading format byte is never the
    // first byte of a JSON text, so a plaintext document from an earlier version never parses as one.
    private const byte FormatVersion = 1;
    private const int KeySizeInBytes = 32;
    private const int NonceSizeInBytes = 12;
    private const int TagSizeInBytes = 16;
    private const int HeaderSizeInBytes = 1 + NonceSizeInBytes + TagSizeInBytes;

    private readonly string _directory;
    private readonly ILocalCacheKeyStore _keyStore;
    private readonly Lock _keySync = new();

    // The one load of the document key every caller shares; reset by ClearAsync, and retried after a
    // load that could not keep a key.
    private Task<byte[]?>? _keyLoad;

    /// <summary>Initializes the store over <paramref name="directory"/>, created on the first write.</summary>
    /// <param name="directory">The folder that holds the documents and nothing else (<see cref="ClearAsync"/> deletes it).</param>
    /// <param name="keyStore">Where the document key is kept, outside <paramref name="directory"/>.</param>
    internal MauiLocalCacheStore(string directory, ILocalCacheKeyStore keyStore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(keyStore);
        _directory = directory;
        _keyStore = keyStore;
    }

    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <inheritdoc />
    /// <remarks>A cancellation by the caller propagates; the previous document stays in place.</remarks>
    public async Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var documentKey = await GetKeyAsync(cancellationToken).ConfigureAwait(false);
        if (documentKey is null)
        {
            // No key could be kept: skip the write rather than store the document readable.
            return;
        }

        var fileName = ToFileName(key);
        var sealedDocument = Seal(documentKey, fileName, JsonSerializer.SerializeToUtf8Bytes(value));
        var path = Path.Combine(_directory, fileName);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + TempExtension;

        try
        {
            Directory.CreateDirectory(_directory);
            await File.WriteAllBytesAsync(tempPath, sealedDocument, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (IOException)
        {
            // Best-effort cache: a failed write keeps the previous document.
        }
        catch (UnauthorizedAccessException)
        {
            // Same disposition.
        }
        finally
        {
            DeleteQuietly(tempPath);
        }
    }

    /// <inheritdoc />
    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var documentKey = await GetKeyAsync(cancellationToken).ConfigureAwait(false);
        if (documentKey is null)
        {
            return default;
        }

        var fileName = ToFileName(key);
        var path = Path.Combine(_directory, fileName);
        try
        {
            if (!File.Exists(path))
            {
                return default;
            }

            var sealedDocument = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var json = Open(documentKey, fileName, sealedDocument);
            if (json is null)
            {
                // Plaintext from an earlier version, a torn file, or a document sealed under another
                // key: it can never be read, so it is not kept.
                DeleteQuietly(path);
                return default;
            }

            return JsonSerializer.Deserialize<T>(json);
        }
        catch (IOException)
        {
            return default;
        }
        catch (UnauthorizedAccessException)
        {
            return default;
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <inheritdoc />
    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        DeleteQuietly(Path.Combine(_directory, ToFileName(key)));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>Deletes the folder and the document key, so nothing written before it can be opened again.</remarks>
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        // Key first: a load racing this sees no key and empties the folder itself.
        await _keyStore.DeleteAsync().ConfigureAwait(false);
        DeleteFolderQuietly();
        lock (_keySync)
        {
            _keyLoad = null;
        }
    }

    /// <summary>
    /// Maps a key to its document's file name, one to one: lowercase ASCII letters, digits, '-' and
    /// '.' stay as they are, and every other character becomes '_' followed by the two lowercase hex
    /// digits of each of its UTF-8 bytes. '_' is itself escaped, so the mapping can be reversed and
    /// two keys never meet; an uppercase letter is escaped, so a case-insensitive file system cannot
    /// merge two keys either.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <returns>The file name, with the document extension.</returns>
    internal static string ToFileName(string key)
    {
        var builder = new StringBuilder(key.Length + DocumentExtension.Length);
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var rune in key.EnumerateRunes())
        {
            if (rune.IsAscii && IsKeptAsIs((char)rune.Value))
            {
                builder.Append((char)rune.Value);
                continue;
            }

            var length = rune.EncodeToUtf8(utf8);
            for (var i = 0; i < length; i++)
            {
                builder.Append('_').Append(utf8[i].ToString("x2", CultureInfo.InvariantCulture));
            }
        }

        return builder.Append(DocumentExtension).ToString();
    }

    private static bool IsKeptAsIs(char character) =>
        char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character is '-' or '.';

    /// <summary>Seals <paramref name="plaintext"/> under <paramref name="key"/>, bound to <paramref name="fileName"/>.</summary>
    private static byte[] Seal(byte[] key, string fileName, byte[] plaintext)
    {
        var sealedDocument = new byte[HeaderSizeInBytes + plaintext.Length];
        sealedDocument[0] = FormatVersion;
        var nonce = sealedDocument.AsSpan(1, NonceSizeInBytes);
        var tag = sealedDocument.AsSpan(1 + NonceSizeInBytes, TagSizeInBytes);
        var ciphertext = sealedDocument.AsSpan(HeaderSizeInBytes);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSizeInBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(fileName));
        return sealedDocument;
    }

    /// <summary>Opens a sealed document, or returns <see langword="null"/> when it is not one this key sealed for <paramref name="fileName"/>.</summary>
    private static byte[]? Open(byte[] key, string fileName, byte[] sealedDocument)
    {
        if (sealedDocument.Length < HeaderSizeInBytes || sealedDocument[0] != FormatVersion)
        {
            return null;
        }

        var plaintext = new byte[sealedDocument.Length - HeaderSizeInBytes];
        try
        {
            using var aes = new AesGcm(key, TagSizeInBytes);
            aes.Decrypt(
                sealedDocument.AsSpan(1, NonceSizeInBytes),
                sealedDocument.AsSpan(HeaderSizeInBytes),
                sealedDocument.AsSpan(1 + NonceSizeInBytes, TagSizeInBytes),
                plaintext,
                Encoding.UTF8.GetBytes(fileName));
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cache.
        }
        catch (UnauthorizedAccessException)
        {
            // Same disposition.
        }
    }

    /// <summary>
    /// The document key, read once per process. When none is stored (the first run of this version,
    /// a sign-out, or a key the OS dropped), the folder is emptied before a new key is created, since
    /// nothing in it can be opened. Returns <see langword="null"/> when the new key cannot be kept.
    /// </summary>
    private async Task<byte[]?> GetKeyAsync(CancellationToken cancellationToken)
    {
        Task<byte[]?> load;
        lock (_keySync)
        {
            if (_keyLoad is null || _keyLoad.IsFaulted || _keyLoad.IsCanceled)
            {
                _keyLoad = LoadKeyAsync();
            }

            load = _keyLoad;
        }

        var key = await load.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            // No key could be kept this time: the next call tries again.
            lock (_keySync)
            {
                if (ReferenceEquals(_keyLoad, load))
                {
                    _keyLoad = null;
                }
            }
        }

        return key;
    }

    private async Task<byte[]?> LoadKeyAsync()
    {
        var stored = await _keyStore.ReadAsync().ConfigureAwait(false);
        if (stored is { Length: KeySizeInBytes })
        {
            return stored;
        }

        DeleteFolderQuietly();
        var created = RandomNumberGenerator.GetBytes(KeySizeInBytes);
        return await _keyStore.WriteAsync(created).ConfigureAwait(false) ? created : null;
    }

    private void DeleteFolderQuietly()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cache.
        }
        catch (UnauthorizedAccessException)
        {
            // Same disposition.
        }
    }
}
