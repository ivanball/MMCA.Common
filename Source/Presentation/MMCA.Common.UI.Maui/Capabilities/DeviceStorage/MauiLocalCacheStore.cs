using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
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
/// created on first use. A document that fails to open is deleted and reads as
/// <see langword="default"/>. When no key can be kept, nothing is written: the cache never falls back
/// to plaintext. <see cref="ClearAsync"/> (what sign-out calls) deletes the folder, the folder earlier
/// versions used, and the key.
/// </para>
/// <para>
/// <b>Plaintext documents from earlier versions are moved, not dropped</b>: the folder also holds the
/// offline write queue, which is the user's pending work. Before the first read or write of a process,
/// every plaintext document in the earlier folder and in this one is sealed under the key and written
/// here, and the plaintext file is deleted only after its sealed copy is in place (in the same folder
/// the sealed copy replaces it in one rename). A plaintext file that is not JSON is deleted, and the
/// count of such files is logged once. A sealed document found when the key had to be created was
/// sealed under a key the OS dropped and is deleted.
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

    private static readonly Action<ILogger, int, Exception?> LogUnreadablePlaintextDropped = LoggerMessage.Define<int>(
        LogLevel.Warning,
        new EventId(1, nameof(LogUnreadablePlaintextDropped)),
        "Deleted {Count} offline cache document(s) from an earlier version that were not readable JSON while moving the cache to encrypted storage.");

    private readonly string _directory;
    private readonly string? _legacyDirectory;
    private readonly ILocalCacheKeyStore _keyStore;
    private readonly ILogger? _logger;
    private readonly Lock _keySync = new();

    // The one load of the document key (and the plaintext move that goes with it) every caller
    // shares; reset by ClearAsync, and retried after a load that could not keep a key.
    private Task<byte[]?>? _keyLoad;

    /// <summary>Initializes the store over <paramref name="directory"/>, created on the first write.</summary>
    /// <param name="directory">The folder that holds the documents and nothing else (<see cref="ClearAsync"/> deletes it).</param>
    /// <param name="keyStore">Where the document key is kept, outside <paramref name="directory"/>.</param>
    /// <param name="legacyDirectory">
    /// The folder earlier versions kept plaintext documents in, when it differs from
    /// <paramref name="directory"/>; its documents are moved here and the folder removed.
    /// </param>
    /// <param name="logger">Optional logger for plaintext documents that could not be moved.</param>
    internal MauiLocalCacheStore(string directory, ILocalCacheKeyStore keyStore, string? legacyDirectory = null, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(keyStore);
        _directory = directory;
        _keyStore = keyStore;
        _legacyDirectory = string.IsNullOrWhiteSpace(legacyDirectory) || IsSameFolder(legacyDirectory, directory)
            ? null
            : legacyDirectory;
        _logger = logger;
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

        await WriteSealedAsync(documentKey, ToFileName(key), JsonSerializer.SerializeToUtf8Bytes(value), cancellationToken)
            .ConfigureAwait(false);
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
                // A torn file or a document sealed under another key: it can never be read, so it is
                // not kept.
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
    /// <remarks>
    /// Deletes the folder, the folder earlier versions used, and the document key, so nothing written
    /// before it can be opened again.
    /// </remarks>
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        // Key first: a load racing this finds no key and starts over with a new one.
        await _keyStore.DeleteAsync().ConfigureAwait(false);
        DeleteFolderQuietly(_directory);
        if (_legacyDirectory is not null)
        {
            DeleteFolderQuietly(_legacyDirectory);
        }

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

    private static bool IsSameFolder(string first, string second) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            StringComparison.Ordinal);

    /// <summary>Seals <paramref name="plaintext"/> under <paramref name="key"/>, bound to <paramref name="fileName"/>.</summary>
    private static byte[] Seal(byte[] key, string fileName, ReadOnlySpan<byte> plaintext)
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

    /// <summary>A plaintext document's JSON without a leading UTF-8 byte order mark, or <see langword="null"/> when it is not JSON.</summary>
    private static ReadOnlyMemory<byte>? ReadPlaintextJson(byte[] content)
    {
        ReadOnlyMemory<byte> json = content.AsMemory();
        if (json.Span.StartsWith(Encoding.UTF8.Preamble))
        {
            json = json[Encoding.UTF8.Preamble.Length..];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return json;
        }
        catch (JsonException)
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

    private static void DeleteFolderQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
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

    /// <summary>Removes <paramref name="directory"/> when nothing is left in it.</summary>
    private static void DeleteFolderIfEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (IOException)
        {
            // A file left behind (a document that could not be moved yet) keeps the folder for the next run.
        }
        catch (UnauthorizedAccessException)
        {
            // Same disposition.
        }
    }

    /// <summary>Deletes every sealed document in <paramref name="directory"/>, leaving plaintext ones to be moved.</summary>
    private static void DeleteSealedDocuments(string directory)
    {
        foreach (var file in ListFiles(directory).Where(IsSealed))
        {
            DeleteQuietly(file);
        }
    }

    private static bool IsSealed(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return stream.ReadByte() == FormatVersion;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string[] ListFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetFiles(directory) : [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Seals <paramref name="plaintext"/> and puts it in place as <paramref name="fileName"/> through a
    /// temp file and one rename. Returns <see langword="false"/> when the file system refused it (the
    /// previous document, if any, stays); a cancellation propagates.
    /// </summary>
    private async Task<bool> WriteSealedAsync(byte[] key, string fileName, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        var sealedDocument = Seal(key, fileName, plaintext.Span);
        var path = Path.Combine(_directory, fileName);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + TempExtension;

        try
        {
            Directory.CreateDirectory(_directory);
            await File.WriteAllBytesAsync(tempPath, sealedDocument, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (IOException)
        {
            // Best-effort cache: a failed write keeps the previous document.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Same disposition.
            return false;
        }
        finally
        {
            DeleteQuietly(tempPath);
        }
    }

    /// <summary>
    /// The document key, loaded once per process together with the move of plaintext documents (see
    /// the class remarks). Returns <see langword="null"/> when no key can be kept; the next call then
    /// tries again.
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
        var key = await _keyStore.ReadAsync().ConfigureAwait(false);
        var keyCreated = false;
        if (key is not { Length: KeySizeInBytes })
        {
            key = RandomNumberGenerator.GetBytes(KeySizeInBytes);
            if (!await _keyStore.WriteAsync(key).ConfigureAwait(false))
            {
                // Plaintext documents stay where they are until a key can be kept.
                return null;
            }

            keyCreated = true;
        }

        if (keyCreated)
        {
            // Sealed documents already here were sealed under a key the OS dropped. They go BEFORE
            // anything is sealed under the new key, so no document this run writes is ever removed.
            DeleteSealedDocuments(_directory);
        }

        var dropped = 0;
        if (_legacyDirectory is not null)
        {
            dropped += await MovePlaintextDocumentsAsync(_legacyDirectory, key).ConfigureAwait(false);
            DeleteFolderIfEmpty(_legacyDirectory);
        }

        dropped += await MovePlaintextDocumentsAsync(_directory, key).ConfigureAwait(false);
        if (dropped > 0 && _logger is not null)
        {
            LogUnreadablePlaintextDropped(_logger, dropped, null);
        }

        return key;
    }

    /// <summary>
    /// Seals every plaintext document in <paramref name="folder"/> into this store's folder, deleting
    /// each plaintext file only once its sealed copy is in place. Also removes leftover temp files, and
    /// sealed documents outside this store's folder (nothing seals there, so no key opens them).
    /// </summary>
    /// <returns>How many plaintext files were deleted because they were not JSON.</returns>
    private async Task<int> MovePlaintextDocumentsAsync(string folder, byte[] key)
    {
        var inPlace = IsSameFolder(folder, _directory);
        var dropped = 0;
        foreach (var file in ListFiles(folder))
        {
            var fileName = Path.GetFileName(file);
            if (!fileName.EndsWith(DocumentExtension, StringComparison.Ordinal))
            {
                // A temp file a killed write left behind; no write of this process has started yet.
                DeleteQuietly(file);
                continue;
            }

            byte[] content;
            try
            {
                content = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if (content.Length > 0 && content[0] == FormatVersion)
            {
                // Already sealed: kept in this folder (under the current key, since stale ones were
                // removed before the key was used); outside it, nothing can open it.
                if (!inPlace)
                {
                    DeleteQuietly(file);
                }

                continue;
            }

            if (ReadPlaintextJson(content) is not { } json)
            {
                DeleteQuietly(file);
                dropped++;
                continue;
            }

            // In this folder the sealed copy replaces the plaintext file in one rename; from another
            // folder the plaintext file goes only after its sealed copy is in place.
            if (await WriteSealedAsync(key, fileName, json, CancellationToken.None).ConfigureAwait(false) && !inPlace)
            {
                DeleteQuietly(file);
            }
        }

        return dropped;
    }
}
