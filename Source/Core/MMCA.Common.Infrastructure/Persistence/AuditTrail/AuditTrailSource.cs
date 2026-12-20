using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <summary>
/// Decides which database holds the trail rows of one entity type. One rule, shared by
/// <see cref="AuditTrailReader"/> and <see cref="AuditTrailWriter"/>, so an explicit event is always
/// written where the history of the same entity is read.
/// </summary>
/// <remarks>
/// <para>
/// The interceptor writes a change row into the database of the entity that changed (that is what
/// makes the write atomic), so a host that splits its modules across several databases has several
/// trail tables. The rule follows the entity: a type name that an entity type configuration claims
/// is served from that entity's own database.
/// </para>
/// <para>
/// Everything else falls back to the <c>Default</c> database of the engine named by
/// <c>AuditTrail:DataSource</c>: a name no configuration claims (a free-form name passed to the
/// writer, or an audited entity mapped with no configuration class of its own), and an entity whose
/// own database holds no trail table (a non-relational engine, which the interceptor never records
/// to). In a single-database host every source collapses onto <c>Default</c>, so both branches
/// name the same database.
/// </para>
/// </remarks>
internal static class AuditTrailSource
{
    /// <summary>
    /// Returns the context whose trail table serves <paramref name="entityType"/>, or
    /// <see langword="null"/> when no candidate database maps the table (the trail is not enabled).
    /// </summary>
    /// <param name="entityType">The full CLR type name recorded on the trail row.</param>
    /// <param name="dbContextFactory">Scoped factory resolving the context of a data source.</param>
    /// <param name="dataSourceResolver">Resolver mapping the configured engine to its physical Default source.</param>
    /// <param name="entityDataSources">The entity-to-database map, or <see langword="null"/> to use the Default source only.</param>
    /// <param name="settings">Bound audit-trail settings (the fallback engine).</param>
    /// <returns>The context to read from or write to, or <see langword="null"/>.</returns>
    public static ApplicationDbContext? FindContext(
        string entityType,
        IDbContextFactory dbContextFactory,
        IDataSourceResolver dataSourceResolver,
        IEntityDataSourceRegistry? entityDataSources,
        AuditTrailSettings settings)
    {
        if (entityDataSources is not null
            && !string.IsNullOrWhiteSpace(entityType)
            && entityDataSources.TryGetDataSourceKey(entityType, out var ownSource)
            && DataSourceEngines.For(ownSource.Engine).Capabilities.IsRelational)
        {
            var ownContext = dbContextFactory.GetDbContext(ownSource);
            if (HasTrailTable(ownContext))
            {
                return ownContext;
            }
        }

        var defaultContext = dbContextFactory.GetDbContext(
            dataSourceResolver.ResolveLogical(settings.DataSource, DataSourceKey.DefaultName));

        return HasTrailTable(defaultContext) ? defaultContext : null;
    }

    /// <summary>
    /// Whether the context's model maps the trail table. A relational source can still lack it when
    /// the host has not enabled the trail, so the model is the authority.
    /// </summary>
    private static bool HasTrailTable(ApplicationDbContext context) =>
        context.Model.FindEntityType(typeof(AuditTrailEntry)) is not null;
}
