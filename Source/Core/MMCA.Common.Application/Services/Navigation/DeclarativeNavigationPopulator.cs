using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Navigation;

namespace MMCA.Common.Application.Services.Navigation;

/// <summary>
/// Generic navigation populator driven by a list of <see cref="INavigationDescriptor{TEntity}"/>
/// declarations. Eliminates the per-entity boilerplate of manually checking which navigations
/// to load and calling <see cref="NavigationLoader"/> for each one.
/// </summary>
/// <remarks>
/// Implements <see cref="INavigationPopulatorCoverage"/> from its descriptors, so the host-start check
/// fails on a cross-data-source navigation no descriptor loads. A request that still reaches such a
/// navigation (a host whose hosted services did not run) logs a warning naming it rather than
/// returning the entity with the navigation silently empty.
/// </remarks>
/// <typeparam name="TEntity">The entity type whose navigations need populating.</typeparam>
/// <param name="unitOfWork">Unit of work for repository access.</param>
/// <param name="descriptors">The navigation descriptors defining what to load.</param>
/// <param name="logger">Logs a requested navigation no descriptor loads.</param>
public partial class DeclarativeNavigationPopulator<TEntity>(
    IUnitOfWork unitOfWork,
    IReadOnlyList<INavigationDescriptor<TEntity>> descriptors,
    ILogger<DeclarativeNavigationPopulator<TEntity>> logger)
    : INavigationPopulator<TEntity>, INavigationPopulatorCoverage
{
    /// <inheritdoc />
    public async Task PopulateAsync(
        IReadOnlyCollection<TEntity> entities,
        NavigationMetadata navigationMetadata,
        bool includeFKs,
        bool includeChildren,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(navigationMetadata);

        if (entities.Count == 0 || navigationMetadata.UnsupportedIncludes.Count == 0)
            return;

        var unsupportedPropertyNames = new HashSet<string>(
            navigationMetadata.UnsupportedIncludes.Select(i => i.PropertyName),
            StringComparer.Ordinal);

        foreach (var descriptor in descriptors)
        {
            var shouldLoad = descriptor.RequiresChildren ? includeChildren : includeFKs;
            if (shouldLoad && unsupportedPropertyNames.Contains(descriptor.PropertyName))
            {
                await descriptor.LoadAsync(entities, unitOfWork, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var navigation in navigationMetadata.UnsupportedIncludes.Where(n => !Handles(n)))
        {
            LogUnhandledNavigation(logger, typeof(TEntity).FullName, navigation.PropertyName);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A descriptor handles a navigation when the property names match and the descriptor is loaded
    /// by the same include flag the navigation is requested with: a child-collection descriptor for a
    /// collection, a foreign-key descriptor for a reference.
    /// </remarks>
    public bool Handles(NavigationPropertyInfo navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);

        var requiresChildren = navigation.Type == NavigationType.ChildCollection;
        return descriptors.Any(d =>
            d.RequiresChildren == requiresChildren
            && string.Equals(d.PropertyName, navigation.PropertyName, StringComparison.Ordinal));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Navigation {EntityType}.{Navigation} cannot be included by its data source and no navigation descriptor loads it; it is returned empty")]
    private static partial void LogUnhandledNavigation(ILogger logger, string? entityType, string navigation);
}
