namespace MMCA.Common.UI.Services.Capabilities.Files;

/// <summary>
/// Reduces a caller- or server-supplied name to a bare file name before anything is written under
/// it, so the value cannot steer a write out of the folder it is meant for.
/// </summary>
/// <remarks>
/// <see cref="Path.Combine(string, string)"/> discards the root outright when its second argument is
/// rooted, and <c>..</c> segments walk out of it, so a name built from entity data or taken from a
/// response header would otherwise decide where a staging delete and write land on a native head's
/// filesystem. <see cref="Path.GetFileName(string)"/> strips separators and directory segments; the
/// two relative-directory names it leaves intact are rejected here.
/// </remarks>
public static class SafeFileName
{
    /// <summary>
    /// Returns <paramref name="fileName"/> reduced to a bare file name (trimmed, directory segments
    /// removed), or <see langword="null"/> when nothing usable is left: an empty or whitespace value,
    /// a value that ends in a separator, <c>.</c> or <c>..</c>.
    /// </summary>
    /// <param name="fileName">The suggested name, possibly carrying directory segments.</param>
    /// <returns>The bare file name, or <see langword="null"/>.</returns>
    public static string? Reduce(string? fileName)
    {
        var safeName = Path.GetFileName(fileName?.Trim() ?? string.Empty);

        return string.IsNullOrEmpty(safeName)
            || string.Equals(safeName, ".", StringComparison.Ordinal)
            || string.Equals(safeName, "..", StringComparison.Ordinal)
                ? null
                : safeName;
    }
}
