using System.Globalization;
using System.Text;
using System.Text.Json;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

/// <summary>
/// MAUI <see cref="ILocalCacheStore"/>: one JSON document per key in a dedicated folder (the
/// registration puts it at <see cref="FolderName"/> under the app data directory). All IO is
/// best-effort: a failed write or an unreadable file reads as <see langword="default"/>.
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
    /// <summary>The folder name the MAUI registration places under the app data directory.</summary>
    public const string FolderName = "mmca-cache";

    private const string DocumentExtension = ".json";
    private const string TempExtension = ".tmp";

    private readonly string _directory;

    /// <summary>Initializes the store over <paramref name="directory"/>, created on the first write.</summary>
    /// <param name="directory">The folder that holds the documents and nothing else (<see cref="ClearAsync"/> deletes it).</param>
    public MauiLocalCacheStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
    }

    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <inheritdoc />
    /// <remarks>A cancellation by the caller propagates; the previous document stays in place.</remarks>
    public async Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var json = JsonSerializer.Serialize(value);
        var path = GetPath(key);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + TempExtension;

        try
        {
            Directory.CreateDirectory(_directory);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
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

        try
        {
            var path = GetPath(key);
            if (!File.Exists(path))
            {
                return default;
            }

            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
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

        DeleteQuietly(GetPath(key));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ClearAsync(CancellationToken cancellationToken = default)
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

        return Task.CompletedTask;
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

    private string GetPath(string key) => Path.Combine(_directory, ToFileName(key));
}
