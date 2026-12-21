using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.Tenancy;

namespace MMCA.Common.Infrastructure.Persistence.DataSources;

/// <summary>
/// Decides which physical databases a sweep over the framework's own relational tables
/// (<c>OutboxMessages</c>, <c>InternalCommands</c>, the audit trail) has to visit on this host: every
/// relational source backing a registered entity, plus the source the caller's settings name as its
/// table's home, expanded once per tenant that keeps its own copy of a source.
/// </summary>
/// <remarks>
/// <para>
/// The outbox processor, the shared internal-command processor and each dedicated internal-command
/// lane, both cleanup services, both operator surfaces and the audit-trail sweep all ask this one
/// question, so the answer lives here rather than
/// being re-derived from the registry, the resolver and the tenancy settings inside each of them.
/// </para>
/// <para>
/// Recomputed per call by every caller: cheap, and tolerant of module assemblies loading after
/// startup. Cosmos sources are skipped because they host none of these tables.
/// </para>
/// </remarks>
/// <param name="entityDataSourceRegistry">Registry enumerating the physical data sources in use.</param>
/// <param name="dataSourceResolver">Resolves the caller's configured home source to a physical one.</param>
/// <param name="tenancyOptions">
/// Bound tenancy settings, used only to discover tenants that keep their own copy of a source: each
/// such database has its own copy of the table that nothing else would reach. Defaulted, so a host
/// without tenancy visits the shared databases only.
/// </param>
public sealed class FrameworkTableTargets(
    IEntityDataSourceRegistry entityDataSourceRegistry,
    IDataSourceResolver dataSourceResolver,
    IOptions<TenancySettings>? tenancyOptions = null)
{
    /// <summary>
    /// The targets a sweep visits when its table has no configured home of its own: every
    /// relational physical source backing a registered entity, deduplicated, then expanded per tenant
    /// that keeps its own copy.
    /// </summary>
    /// <returns>The targets to sweep, in a deterministic order.</returns>
    public IReadOnlyList<TenantDataSourceTarget> Relational() =>
        TenantDataSourceTargets.Expand(RelationalSourcesInUse().Distinct(), tenancyOptions?.Value);

    /// <summary>
    /// As <see cref="Relational()"/>, plus the source the caller's own settings name as its table's
    /// home (the outbox publish target, the internal-command scheduling target), unless that
    /// setting names an engine that hosts no framework tables.
    /// </summary>
    /// <param name="homeEngine">The engine the caller's settings name.</param>
    /// <param name="homeDatabaseName">The logical database name the caller's settings name.</param>
    /// <returns>The targets to sweep, in a deterministic order.</returns>
    public IReadOnlyList<TenantDataSourceTarget> Relational(DataSource homeEngine, string homeDatabaseName)
    {
        var sources = RelationalSourcesInUse();

        if (DataSourceEngines.For(homeEngine).Capabilities.IsRelational)
        {
            sources = sources.Append(dataSourceResolver.ResolveLogical(homeEngine, homeDatabaseName));
        }

        return TenantDataSourceTargets.Expand(sources.Distinct(), tenancyOptions?.Value);
    }

    /// <summary>
    /// As <see cref="Relational(DataSource, string)"/>, optionally narrowed to the one target an
    /// operator named. The name is matched case-insensitively against the target's display form
    /// (<see cref="TenantDataSourceTarget.ToString"/>), which is the name the operator surfaces report.
    /// </summary>
    /// <param name="homeEngine">The engine the caller's settings name.</param>
    /// <param name="homeDatabaseName">The logical database name the caller's settings name.</param>
    /// <param name="targetName">The target to keep, or <see langword="null"/> to keep every target.</param>
    /// <returns>The matching targets; empty when the name matches nothing this host owns.</returns>
    public IReadOnlyList<TenantDataSourceTarget> Named(DataSource homeEngine, string homeDatabaseName, string? targetName)
    {
        var targets = Relational(homeEngine, homeDatabaseName);

        return targetName is null
            ? targets
            : [.. targets.Where(t => string.Equals(t.ToString(), targetName, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>
    /// Resolves the ONE physical source that holds an opt-in framework table with a configured home
    /// (refresh sessions, permission grants, passkeys, view-as grants, feature-flag overrides, machine
    /// clients, webhook subscriptions): the source the registry maps <typeparamref name="TEntity"/> to
    /// when an entity configuration registered it, otherwise the configured
    /// <paramref name="configuredDataSourceName"/> on the engine the resolver answers for the default
    /// source. Every store and every sweep over such a table goes through this one method, so a
    /// sweep can never visit a different database than its store reads.
    /// </summary>
    /// <remarks>
    /// The configured NAME is used verbatim; only the engine goes through the resolver, so a host that
    /// configures no SQL Server connection string gets the engine it does configure rather than a
    /// context over an empty connection string. A table with no configured home of its own (the
    /// notification tables) does not use this method: falling back to a guessed name could aim its
    /// sweep at a database the table does not live in.
    /// </remarks>
    /// <typeparam name="TEntity">The framework entity whose table is being located.</typeparam>
    /// <param name="registry">The entity-to-source registry.</param>
    /// <param name="resolver">Resolves the engine of the default logical source.</param>
    /// <param name="configuredDataSourceName">The data source name the feature's settings name.</param>
    /// <returns>The physical source holding the table.</returns>
    internal static DataSourceKey ResolveHome<TEntity>(
        IEntityDataSourceRegistry registry,
        IDataSourceResolver resolver,
        string configuredDataSourceName) =>
        registry.TryGetDataSourceKey(typeof(TEntity).FullName!, out var key)
            ? key
            : new DataSourceKey(
                resolver.ResolveLogical(DataSource.SQLServer, DataSourceKey.DefaultName).Engine,
                configuredDataSourceName);

    /// <summary>
    /// The source a row is written to when its caller names no owner: the home the caller's own
    /// settings name (the outbox publish target, the internal-command scheduling target).
    /// </summary>
    /// <param name="homeEngine">The engine the caller's settings name.</param>
    /// <param name="homeDatabaseName">The logical database name the caller's settings name.</param>
    /// <returns>The physical source of the configured home.</returns>
    internal DataSourceKey Home(DataSource homeEngine, string homeDatabaseName) =>
        dataSourceResolver.ResolveLogical(homeEngine, homeDatabaseName);

    /// <summary>
    /// The source a row is written to when its caller names the entity it belongs with
    /// (<c>IEventBus.PublishForAsync</c>, <c>IInternalCommandScheduler.ScheduleForAsync</c>): the
    /// database the registry maps <paramref name="owner"/> to, so the row commits with the caller's
    /// change to that entity.
    /// </summary>
    /// <remarks>
    /// An owner the registry does not know is a programming error, never a routing fallback: writing
    /// the row to the configured home instead would bring back the second commit this routing exists
    /// to remove, with no sign of it.
    /// </remarks>
    /// <param name="owner">The entity type the row belongs with.</param>
    /// <param name="caller">The class making the call, for the message.</param>
    /// <returns>The physical source that owns <paramref name="owner"/>.</returns>
    /// <exception cref="InvalidOperationException">No entity type configuration registers <paramref name="owner"/>.</exception>
    internal DataSourceKey OwnedBy(Type owner, string caller)
    {
        try
        {
            return entityDataSourceRegistry.GetDataSourceKey(owner);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"{caller} cannot write a message to the data source of '{owner.FullName}': no entity type configuration registers that type, so no database owns it. Name an entity the calling module saves.",
                ex);
        }
    }

    private IEnumerable<DataSourceKey> RelationalSourcesInUse() =>
        entityDataSourceRegistry.GetPhysicalSourcesInUse()
            .Where(static key => DataSourceEngines.For(key.Engine).Capabilities.IsRelational);
}
