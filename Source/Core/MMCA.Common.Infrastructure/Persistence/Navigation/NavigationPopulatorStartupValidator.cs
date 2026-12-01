using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Infrastructure.Persistence.DataSources;

namespace MMCA.Common.Infrastructure.Persistence.Navigation;

/// <summary>
/// Fails the host at start when a navigation EF Core cannot include has no populator to load it,
/// instead of letting every read with includes return that navigation empty (ADR-002).
/// <para>
/// A navigation is unsupported when its two entities live in different databases, or on an engine
/// without relational includes (Cosmos DB), or when the target entity is not mapped in this host at
/// all. Such a navigation is loaded only by the entity's <see cref="INavigationPopulator{TEntity}"/>.
/// The check classifies every <c>[Navigation]</c> of every entity this host maps exactly as the query
/// path does (<see cref="NavigationMetadataProvider"/>), and for each unsupported one asks the
/// registered populator whether it handles it (<see cref="INavigationPopulatorCoverage"/>): the
/// open-generic <see cref="NullNavigationPopulator{TEntity}"/> default handles nothing, a
/// <see cref="DeclarativeNavigationPopulator{TEntity}"/> handles what its descriptors name, and a
/// hand-written populator that does not declare its coverage is trusted.
/// </para>
/// <para>
/// A host whose navigations all share one relational database (every same-module navigation in a
/// single-database or database-per-module host) has nothing unsupported, so the check resolves no
/// populator and costs one reflection pass. Registered by <c>AddInfrastructure</c> through
/// <c>TryAddEnumerable</c>, so several modules calling it run the check once.
/// </para>
/// </summary>
/// <param name="assemblyProvider">The configuration assemblies the entity registry scans.</param>
/// <param name="registry">The registry that says which entities this host maps.</param>
/// <param name="dataSourceService">Answers whether two entities support an include between them.</param>
/// <param name="scopeFactory">Creates the scope the populators are resolved in.</param>
internal sealed class NavigationPopulatorStartupValidator(
    IEntityConfigurationAssemblyProvider assemblyProvider,
    IEntityDataSourceRegistry registry,
    IDataSourceService dataSourceService,
    IServiceScopeFactory scopeFactory) : IHostedService
{
    private static readonly MethodInfo BuildIncludesMethod =
        typeof(NavigationMetadataProvider).GetMethod(nameof(NavigationMetadataProvider.BuildIncludes))!;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var uncovered = await FindUncoveredNavigationsAsync().ConfigureAwait(false);
        if (uncovered.Count != 0)
        {
            throw new InvalidOperationException(
                "These navigations cannot be included by their data source (the two entities live in different "
                + "databases or on a non-relational engine, or the target entity is not mapped in this host) and no "
                + "INavigationPopulator<TEntity> loads them, so every read that includes them would return them empty: "
                + string.Join("; ", uncovered)
                + ". Register a DeclarativeNavigationPopulator<TEntity> for the entity with a navigation descriptor for "
                + "each one (ADR-002).");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Every unsupported navigation no registered populator handles, as
    /// <c>{Entity}.{Navigation} -&gt; {TargetEntity}</c>, ordered for a stable message.
    /// </summary>
    /// <returns>The uncovered navigations; empty when the host is consistent.</returns>
    internal async Task<IReadOnlyList<string>> FindUncoveredNavigationsAsync()
    {
        var metadataProvider = new NavigationMetadataProvider(dataSourceService);
        var uncovered = new List<string>();
        AsyncServiceScope? scope = null;

        try
        {
            foreach (var entityType in MappedEntityTypes())
            {
                var unsupported = UnsupportedNavigations(metadataProvider, entityType);
                if (unsupported.Count == 0)
                {
                    continue;
                }

                // Created on the first entity that needs one: a host with no unsupported navigation
                // resolves nothing.
                scope ??= scopeFactory.CreateAsyncScope();
                var populator = scope.Value.ServiceProvider.GetService(
                    typeof(INavigationPopulator<>).MakeGenericType(entityType));

                uncovered.AddRange(unsupported
                    .Where(navigation => !IsHandled(populator, navigation))
                    .Select(navigation => $"{entityType.FullName}.{navigation.PropertyName} -> {navigation.TargetEntityType.FullName}"));
            }
        }
        finally
        {
            if (scope is { } created)
            {
                await created.DisposeAsync().ConfigureAwait(false);
            }
        }

        uncovered.Sort(StringComparer.Ordinal);
        return uncovered;
    }

    private static bool IsHandled(object? populator, NavigationPropertyInfo navigation) => populator switch
    {
        null => false,
        INavigationPopulatorCoverage coverage => coverage.Handles(navigation),
        _ => true,
    };

    private IEnumerable<Type> MappedEntityTypes() =>
        EntityDataSourceRegistry.EnumerateEntityConfigurations(assemblyProvider.GetConfigurationAssemblies())
            .Select(configuration => configuration.EntityType)
            .Distinct()
            .Where(entityType => entityType.FullName is { } name && registry.TryGetDataSourceKey(name, out _));

    // Both include kinds, through the provider the query path itself uses, so this check and a real
    // read cannot classify a navigation differently.
    private static IReadOnlyList<NavigationPropertyInfo> UnsupportedNavigations(
        NavigationMetadataProvider metadataProvider,
        Type entityType)
    {
        var metadata = (NavigationMetadata)BuildIncludesMethod
            .MakeGenericMethod(entityType)
            .Invoke(metadataProvider, [true, true])!;

        return metadata.UnsupportedIncludes;
    }
}
