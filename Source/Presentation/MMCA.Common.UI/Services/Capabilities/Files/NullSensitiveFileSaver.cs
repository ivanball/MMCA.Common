namespace MMCA.Common.UI.Services.Capabilities.Files;

/// <summary>
/// Default <see cref="ISensitiveFileSaver"/>: no way to save, so every call reports
/// <see langword="false"/> and writes nothing. It still applies the contract's file-name check, so a
/// caller bug (a name with nothing usable left) throws here exactly as it does on the browser and
/// MAUI heads, which override it.
/// </summary>
public sealed class NullSensitiveFileSaver : ISensitiveFileSaver
{
    /// <inheritdoc />
    public Task<bool> SaveAsync(
        string fileName,
        string contentType,
        byte[] content,
        string shareTitle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        _ = SafeFileName.Reduce(fileName)
            ?? throw new ArgumentException("The file name has no usable file name left.", nameof(fileName));

        return Task.FromResult(false);
    }
}
