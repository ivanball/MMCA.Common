using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Tenancy;

namespace MMCA.Common.Infrastructure.Persistence.DataSources;

/// <summary>
/// One unit of work for a background sweep: a physical data source, optionally viewed as one
/// tenant. <see cref="TenantId"/> is <see langword="null"/> for the shared database and set for a
/// tenant that keeps its own copy of the source.
/// </summary>
/// <param name="Source">The physical data source to work against.</param>
/// <param name="TenantId">The tenant whose own database to work against, or null for the shared one.</param>
public readonly record struct TenantDataSourceTarget(DataSourceKey Source, string? TenantId)
{
    /// <summary>A log-friendly rendering that names the tenant when there is one.</summary>
    /// <returns>The source name, with the tenant appended for a per-tenant target.</returns>
    public override string ToString() =>
        TenantId is null
            ? Source.ToString()
            : string.Concat(Source.ToString(), " (tenant ", TenantId, ")");
}

/// <summary>
/// Expands the physical data sources a background service owns into the targets it must actually
/// visit once database-per-tenant is in play.
/// </summary>
/// <remarks>
/// <para>
/// A shared-schema tenant needs nothing here: its rows live in the shared database, which the
/// null-tenant target already drains. The outbox's <c>TenantId</c> column does not partition that
/// drain: it records the raising scope's tenant, which the processor restores around each row's
/// delivery, so one batch can hold rows of several shared-schema tenants.
/// </para>
/// <para>
/// A tenant with its own database is invisible to the shared sweep: its outbox rows, and its trail
/// rows, are in a database nothing else opens. So each such tenant contributes one extra target per
/// source it overrides, and the sweep sets the tenant on its scope before asking for the context,
/// which is what routes the context at that tenant's connection string.
/// </para>
/// </remarks>
public static class TenantDataSourceTargets
{
    /// <summary>
    /// Produces the shared target for every source, followed by one target per (tenant, overridden
    /// source) pair.
    /// </summary>
    /// <param name="sources">The physical sources the caller owns.</param>
    /// <param name="settings">Bound tenancy settings, or null when tenancy was never registered.</param>
    /// <returns>The targets to sweep, in a deterministic order.</returns>
    public static List<TenantDataSourceTarget> Expand(
        IEnumerable<DataSourceKey> sources,
        TenancySettings? settings)
    {
        var sourceList = sources as IReadOnlyCollection<DataSourceKey> ?? [.. sources];
        var targets = new List<TenantDataSourceTarget>(sourceList.Count);

        foreach (var source in sourceList)
        {
            targets.Add(new TenantDataSourceTarget(source, null));
        }

        if (settings is null || settings.Tenants.Count == 0)
        {
            return targets;
        }

        foreach (var (tenantId, tenant) in settings.Tenants)
        {
            foreach (var source in sourceList)
            {
                if (tenant.DataSources.TryGetValue(source.Name, out var over)
                    && !string.IsNullOrWhiteSpace(TenancySettingsValidator.ConnectionStringFor(source.Engine, over)))
                {
                    targets.Add(new TenantDataSourceTarget(source, tenantId));
                }
            }
        }

        return targets;
    }

    /// <summary>
    /// The targets of a table that lives in one source: the shared database, then each tenant that
    /// keeps its own copy of that source.
    /// </summary>
    /// <param name="services">The scope to read the tenancy settings from; a host without tenancy has none.</param>
    /// <param name="source">The one physical source holding the table.</param>
    /// <returns>The targets to sweep, in a deterministic order.</returns>
    internal static List<TenantDataSourceTarget> ExpandHome(IServiceProvider services, DataSourceKey source) =>
        Expand([source], services.GetService<IOptions<TenancySettings>>()?.Value);

    /// <summary>
    /// Creates a DI scope for one target and, when the target is a tenant's own database, sets that
    /// tenant on the scope. Call it BEFORE asking the scope for a context: the tenant is what routes
    /// the scoped context factory to the tenant's connection string, and it is also what the query
    /// filter reads.
    /// </summary>
    /// <param name="scopeFactory">The root scope factory.</param>
    /// <param name="target">The target the scope will work against.</param>
    /// <returns>The new scope; the caller owns its disposal.</returns>
    /// <remarks>
    /// The explicit target always wins over the origin of an enclosing background hop or in-process
    /// event dispatch (<c>AmbientOrigin.Current</c>, which a scope created inside an outbox, broker or
    /// internal command delivery, or inside an event handler, otherwise inherits): the scope's tenant
    /// context is created with that origin withdrawn, so a scope for another tenant does not collide
    /// with the enclosing tenant, and a shared-target scope stays unresolved and routes to the shared
    /// source. It is therefore the way for an event handler to work for another tenant, or, by calling
    /// <c>ITenantContext.SetAllTenants()</c> on a shared-target scope, for all of them. Only the tenant
    /// is the target's: the user and the correlation id are still the enclosing ones.
    /// </remarks>
    public static IServiceScope CreateTenantScope(this IServiceScopeFactory scopeFactory, TenantDataSourceTarget target)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);

        var scope = scopeFactory.CreateScope();
        using (Context.AmbientOrigin.Suppress())
        {
            if (target.TenantId is { } tenantId)
            {
                scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);
            }
            else
            {
                // Resolved now, while the origin is withdrawn, so the shared target stays unresolved.
                _ = scope.ServiceProvider.GetService<ITenantContext>();
            }
        }

        return scope;
    }
}
