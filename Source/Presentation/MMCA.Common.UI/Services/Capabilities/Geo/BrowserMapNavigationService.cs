using MMCA.Common.UI.Services.Capabilities.Interop;

namespace MMCA.Common.UI.Services.Capabilities.Geo;

/// <summary>
/// Browser <see cref="IMapNavigationService"/>: opens a Google Maps search for the address (with the
/// label searched alongside it, since the web endpoint has no label parameter) in a new tab via
/// <see cref="IExternalLinkService"/> (no native maps app on the web).
/// </summary>
public sealed class BrowserMapNavigationService : IMapNavigationService
{
    private readonly IExternalLinkService _externalLinkService;

    /// <summary>Initializes the service over the host's external-link opener.</summary>
    public BrowserMapNavigationService(IExternalLinkService externalLinkService) =>
        _externalLinkService = externalLinkService;

    /// <inheritdoc />
    public Task<bool> OpenAddressAsync(string address, string? label, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);

        return _externalLinkService.OpenAsync(MapLaunchUris.ForBrowser(address, label), cancellationToken);
    }
}
