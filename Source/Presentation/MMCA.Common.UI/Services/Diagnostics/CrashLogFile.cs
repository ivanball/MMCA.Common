using System.Text.Json;
using System.Text.Json.Serialization;

namespace MMCA.Common.UI.Services.Diagnostics;

/// <summary>
/// The small file that carries the last crash records over a restart of the app: one JSON object per
/// line, at most <see cref="MaxEntries"/> of them, oldest first. It is written while the process may
/// be about to end and read while the app starts, so no failure of the file system ever escapes.
/// </summary>
/// <param name="path">The file's full path. Its folder is created when it is missing.</param>
internal sealed class CrashLogFile(string path)
{
    /// <summary>The number of records kept.</summary>
    internal const int MaxEntries = 20;

    /// <summary>The longest text kept of a record's message and of its exception.</summary>
    internal const int MaxTextLength = 4000;

    /// <summary>Reads the stored records; an unreadable line is skipped and an unreadable file is empty.</summary>
    /// <returns>The records, oldest first.</returns>
    internal IReadOnlyList<InAppLogEntry> Read()
    {
        try
        {
            return File.Exists(path)
                ? [.. File.ReadAllLines(path).Select(Parse).OfType<InAppLogEntry>().TakeLast(MaxEntries)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Adds a record and drops the oldest ones over <see cref="MaxEntries"/>. The new content replaces
    /// the file in one step, so a process that ends halfway leaves the earlier records readable.
    /// </summary>
    /// <param name="entry">The record to keep.</param>
    internal void Append(InAppLogEntry entry)
    {
        var kept = Read()
            .Append(entry with { Message = Shorten(entry.Message), Exception = entry.Exception is null ? null : Shorten(entry.Exception) })
            .TakeLast(MaxEntries)
            .Select(record => JsonSerializer.Serialize(record, CrashLogJsonContext.Default.InAppLogEntry));
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
            }

            var next = path + ".new";
            File.WriteAllLines(next, kept);
            File.Move(next, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The record stays in memory; there is nowhere else to report this.
        }
    }

    /// <summary>Removes the file.</summary>
    internal void Delete()
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next record replaces the file.
        }
    }

    private static string Shorten(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength];

    private static InAppLogEntry? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, CrashLogJsonContext.Default.InAppLogEntry);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Source-generated JSON for <see cref="CrashLogFile"/>, so it also works in a trimmed app.</summary>
[JsonSerializable(typeof(InAppLogEntry))]
internal sealed partial class CrashLogJsonContext : JsonSerializerContext;
