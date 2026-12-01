namespace MMCA.Common.UI.Services.Capabilities.Files;

/// <summary>
/// Default <see cref="ISensitiveFileSaver"/>: no way to save, so every call reports
/// <see langword="false"/> and writes nothing. Browser and MAUI heads override it.
/// </summary>
public sealed class NullSensitiveFileSaver : ISensitiveFileSaver
{
    /// <inheritdoc />
    public Task<bool> SaveAsync(
        string fileName,
        string contentType,
        byte[] content,
        string shareTitle,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
