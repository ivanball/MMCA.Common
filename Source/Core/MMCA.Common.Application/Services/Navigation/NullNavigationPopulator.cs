using MMCA.Common.Application.Interfaces.Navigation;

namespace MMCA.Common.Application.Services.Navigation;

/// <summary>
/// No-op implementation of <see cref="INavigationPopulator{TEntity}"/> for entities
/// that have no unsupported navigation properties requiring manual loading.
/// Registered by <c>AddApplication()</c> as the open-generic default for every entity, so a module
/// registers a populator only for an entity with a cross-data-source navigation. It handles no
/// navigation, so the host-start check fails when a cross-source navigation is left on it.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
public sealed class NullNavigationPopulator<TEntity> : INavigationPopulator<TEntity>, INavigationPopulatorCoverage
{
    /// <inheritdoc />
    public Task PopulateAsync(
        IReadOnlyCollection<TEntity> entities,
        NavigationMetadata navigationMetadata,
        bool includeFKs,
        bool includeChildren,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public bool Handles(NavigationPropertyInfo navigation) => false;
}
