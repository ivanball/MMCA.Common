namespace MMCA.Common.Application.Interfaces.Navigation;

/// <summary>
/// Navigation properties split into supported (loaded by EF Core <c>.Include()</c>) and unsupported
/// (loaded by hand) groups, by what the data source can do. Populated by
/// <see cref="Services.Navigation.NavigationMetadataProvider"/> and consumed by
/// <see cref="Services.Query.EntityQueryPipeline"/> to determine which navigations
/// use EF Core includes vs manual batch loading.
/// </summary>
public sealed class NavigationMetadata
{
    private readonly List<NavigationPropertyInfo> _supportedIncludes = [];
    private readonly List<NavigationPropertyInfo> _unsupportedIncludes = [];

    /// <summary>Navigations that can be loaded via EF Core <c>.Include()</c> (same data source).</summary>
    public IReadOnlyList<NavigationPropertyInfo> SupportedIncludes => _supportedIncludes;

    /// <summary>Navigations that require manual batch loading (cross data source).</summary>
    public IReadOnlyList<NavigationPropertyInfo> UnsupportedIncludes => _unsupportedIncludes;

    /// <summary>Adds a navigation property to the supported (EF Core include) list.</summary>
    /// <param name="info">The navigation property metadata.</param>
    internal void AddSupported(NavigationPropertyInfo info) => _supportedIncludes.Add(info);

    /// <summary>Adds a navigation property to the unsupported (manual loading) list.</summary>
    /// <param name="info">The navigation property metadata.</param>
    internal void AddUnsupported(NavigationPropertyInfo info) => _unsupportedIncludes.Add(info);

    /// <summary>Adds multiple navigation properties to the supported list.</summary>
    /// <param name="infos">The navigation property metadata items.</param>
    internal void AddSupportedRange(IEnumerable<NavigationPropertyInfo> infos) => _supportedIncludes.AddRange(infos);

    /// <summary>Adds multiple navigation properties to the unsupported list.</summary>
    /// <param name="infos">The navigation property metadata items.</param>
    internal void AddUnsupportedRange(IEnumerable<NavigationPropertyInfo> infos) => _unsupportedIncludes.AddRange(infos);
}
