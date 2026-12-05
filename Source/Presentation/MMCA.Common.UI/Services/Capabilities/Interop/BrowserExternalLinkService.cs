namespace MMCA.Common.UI.Services.Capabilities.Interop;

/// <summary>
/// Browser <see cref="IExternalLinkService"/>: anchors keep their native
/// <c>target="_blank"</c> behavior (<see cref="InterceptsLinks"/> is <see langword="false"/>);
/// programmatic opens (maps fallback) go through <c>window.open</c>. A URI that is not on the
/// external-link allow-list (<c>ExternalLinkScheme</c>), such as <c>javascript:</c> or <c>data:</c>,
/// reports <see langword="false"/> without reaching the script, like the MAUI sibling.
/// </summary>
public sealed class BrowserExternalLinkService : IExternalLinkService
{
    private readonly CapabilitiesJsModule _module;

    /// <summary>Initializes the service over the shared capabilities JS module.</summary>
    public BrowserExternalLinkService(CapabilitiesJsModule module) => _module = module;

    /// <inheritdoc />
    public bool InterceptsLinks => false;

    /// <inheritdoc />
    public async Task<bool> OpenAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!ExternalLinkScheme.IsAllowed(uri))
        {
            return false;
        }

        // Null when JS interop is unavailable (prerender, a torn-down circuit): nothing was opened.
        var opened = await _module
            .InvokeOrDefaultAsync<bool?>("openExternal", [uri.ToString()], cancellationToken)
            .ConfigureAwait(false);
        return opened ?? false;
    }
}
