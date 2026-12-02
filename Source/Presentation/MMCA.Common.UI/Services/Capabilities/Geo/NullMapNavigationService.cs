namespace MMCA.Common.UI.Services.Capabilities.Geo;

/// <summary>
/// Default <see cref="IMapNavigationService"/>: no maps integration, so neither the address nor the
/// label is shown anywhere; reports failure.
/// </summary>
public sealed class NullMapNavigationService : IMapNavigationService
{
    /// <inheritdoc />
    public Task<bool> OpenAddressAsync(string address, string? label, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
