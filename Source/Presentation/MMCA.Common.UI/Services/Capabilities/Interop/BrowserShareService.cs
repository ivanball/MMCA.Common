namespace MMCA.Common.UI.Services.Capabilities.Interop;

/// <summary>
/// Browser <see cref="IShareService"/> over <c>navigator.share</c>. Reports
/// <see langword="false"/> where the Web Share API is unavailable (desktop Firefox,
/// insecure contexts) or the browser refused the share, so callers fall back to copy-link. A share
/// sheet the user dismissed reports <see langword="true"/>: a share UI was presented, as on the MAUI
/// head. File sharing is unsupported.
/// </summary>
public sealed class BrowserShareService : IShareService
{
    private readonly CapabilitiesJsModule _module;

    /// <summary>Initializes the service over the shared capabilities JS module.</summary>
    public BrowserShareService(CapabilitiesJsModule module) => _module = module;

    /// <inheritdoc />
    public async Task<bool> ShareLinkAsync(string title, Uri uri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);

        var shared = await _module
            .InvokeOrDefaultAsync<bool?>("shareLink", [title, uri.ToString()], cancellationToken)
            .ConfigureAwait(false);
        return shared == true;
    }

    /// <inheritdoc />
    public Task<bool> ShareFileAsync(string title, string filePath, string contentType, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
