namespace MMCA.Common.Application.Interfaces.Navigation;

/// <summary>
/// Declares which navigations an <see cref="INavigationPopulator{TEntity}"/> loads, so the host-start
/// check can prove that every navigation EF Core cannot include (a cross-data-source one) has a loader.
/// </summary>
/// <remarks>
/// <see cref="Services.Navigation.DeclarativeNavigationPopulator{TEntity}"/> answers from its descriptors
/// and <see cref="Services.Navigation.NullNavigationPopulator{TEntity}"/> handles nothing. A hand-written
/// populator that does not implement this interface is trusted to handle every navigation of its entity,
/// because nothing about its code can be inspected.
/// </remarks>
public interface INavigationPopulatorCoverage
{
    /// <summary>Whether the populator loads <paramref name="navigation"/> when it is requested.</summary>
    /// <param name="navigation">A navigation the data source cannot include.</param>
    /// <returns><see langword="true"/> when the populator loads it.</returns>
    bool Handles(NavigationPropertyInfo navigation);
}
