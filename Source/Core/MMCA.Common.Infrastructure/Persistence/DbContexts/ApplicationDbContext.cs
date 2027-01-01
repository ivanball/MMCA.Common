using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Shared.Identifiers;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

/// <summary>
/// Base DbContext shared by all data-source-specific contexts (SQL Server, PostgreSQL, Cosmos, SQLite).
/// Cross-cutting concerns (audit stamping, domain event capture/dispatch) are handled by
/// <see cref="AuditSaveChangesInterceptor"/> and <see cref="DomainEventSaveChangesInterceptor"/>.
/// This class provides the global named query filters (<c>SoftDelete</c> and <c>Tenant</c>) and
/// model configuration.
/// <para>
/// One instance exists per <b>physical data source</b> (database): the same context class is
/// instantiated multiple times with different <see cref="PhysicalDataSource"/> values, each
/// building a model containing only its own database's entities
/// (see <see cref="DataSourceModelCacheKeyFactory"/>).
/// </para>
/// </summary>
/// <param name="options">EF Core options forwarded to <see cref="DbContext"/>.</param>
/// <param name="serviceProvider">Service provider used when applying entity configurations and resolving interceptors.</param>
/// <param name="assemblyProvider">Provides module assemblies containing entity configurations.</param>
/// <param name="physicalDataSource">The physical data source (database) this context instance targets.</param>
public abstract partial class ApplicationDbContext(
    DbContextOptions options,
    IServiceProvider serviceProvider,
    IEntityConfigurationAssemblyProvider assemblyProvider,
    PhysicalDataSource physicalDataSource)
    : DbContext(options)
{
    /// <summary>Gets the physical data source key (engine + database name) this context targets.</summary>
    public DataSourceKey DataSourceKey => physicalDataSource.Key;

    /// <summary>
    /// Gets the engine this context targets: what it can do (for example whether it hosts the
    /// framework's relational tables, so the transactional outbox, which Cosmos DB does not) and how
    /// its SQL and keys are shaped.
    /// </summary>
    internal IDataSourceEngine Engine => DataSourceEngines.For(physicalDataSource.Key.Engine);

    /// <summary>
    /// The model annotation that carries the engine of the model being built while entity
    /// configurations are applied (read by <c>EntityTypeConfiguration.EffectiveEngine</c>).
    /// </summary>
    internal const string EngineAnnotation = "MMCA:Engine";

    /// <summary>
    /// The model contributors (ADR-148) that apply to THIS context's physical source, in the order
    /// <see cref="OnModelCreating"/> runs them (by <see cref="IModelContributor.Phase"/>, then
    /// registration order). Resolved once in <see cref="OnConfiguring"/> from the root provider (the
    /// same place the interceptors are resolved) and read by <see cref="OnModelCreating"/>, because
    /// <c>OnModelCreating</c> must not depend on anything the model cache key does not cover: the key
    /// carries <see cref="ModelContributorKey"/>, the same list by type.
    /// <para>
    /// Every optional table the framework ships (stored permission grants, feature-flag overrides,
    /// view-as grants, passkeys, machine clients, webhook subscriptions, the job store, the change
    /// trail, refresh sessions) arrives this way, registered by its feature's own <c>AddX</c> call or by <c>AddInfrastructure</c>, with
    /// its gate in the contributor's <see cref="IModelContributor.AppliesTo"/>. A host that registers
    /// none, or whose contributors all decline this source, builds exactly the base model, so its
    /// migrations never see a table it did not opt into.
    /// </para>
    /// </summary>
    private IModelContributor[] _modelContributors = [];

    /// <summary>
    /// Whether the host registered the change trail's interceptor (<c>AddAuditTrail</c>), set in
    /// <see cref="OnConfiguring"/>. Gates the key fix-up transaction: without the interceptor nothing
    /// is ever pending.
    /// </summary>
    private bool _auditTrailRegistered;

    /// <summary>
    /// The model key of each registry instance, computed once: a context is created per scope, the
    /// registry is a host singleton, and the weak table lets a registry (and its key) be collected with
    /// the provider that owns it.
    /// </summary>
    private static readonly ConditionalWeakTable<StronglyTypedIdRegistry, string> StronglyTypedIdModelKeys = [];

    /// <summary>
    /// Gets the applying model contributors (<see cref="_modelContributors"/>) as one string of
    /// assembly-qualified type names in application order, or empty when none applies. Read by
    /// <see cref="DataSourceModelCacheKeyFactory"/> so that two contexts of one type on one source but
    /// with different contributor sets never share a cached model. Meaningful once
    /// <see cref="OnConfiguring"/> has run, which EF guarantees before it asks for the model.
    /// <para>
    /// The TYPES, never instance state, which is sound because <see cref="IModelContributor.Configure"/>
    /// is required to depend only on its type and the engine (the interface's remarks): every model
    /// difference a host's settings make is decided in <see cref="IModelContributor.AppliesTo"/>, and so
    /// shows up here as a type joining or leaving the list. A new optional table needs nothing here,
    /// which is the point of the extension point (<c>ModelCacheKeyGateTests</c> proves the key moves
    /// with every framework contributor).
    /// </para>
    /// </summary>
    internal string ModelContributorKey =>
        field ??= string.Join('|', _modelContributors.Select(contributor => contributor.GetType().AssemblyQualifiedName));

    /// <summary>
    /// Gets the identifier types of the host's <see cref="StronglyTypedIdRegistry"/> as one string of
    /// assembly-qualified names in the registry's own order (by full name), or empty when the host
    /// registers none. Resolved in <see cref="OnConfiguring"/> beside the gates and read by
    /// <see cref="DataSourceModelCacheKeyFactory"/>, because <see cref="ConfigureConventions"/> maps every
    /// declared wrapper to its primitive, so the declared set changes the model. Content, never the
    /// registry instance: two registries that declare the same types build the same model and must share it.
    /// </summary>
    internal string StronglyTypedIdModelKey { get; private set; } = string.Empty;

    /// <summary>Gets the resolved connection information for this context's physical data source.</summary>
    internal PhysicalDataSource PhysicalSource => physicalDataSource;

    /// <summary>
    /// Live accessor for the tenant the owning scope runs as, assigned by the scoped
    /// <see cref="Factory.DbContextFactory"/> at context creation. Left <see langword="null"/> for a
    /// context created outside a scope (design time, a directly-constructed test context), which
    /// reads as "no tenant".
    /// </summary>
    /// <remarks>
    /// An accessor rather than a copied value on purpose. A context can be created before the
    /// request's tenant is resolved (a middleware ordering detail no persistence code should depend
    /// on), and a copy taken at that moment would pin the context to the wrong answer for its whole
    /// life. Reading through the delegate at query and save time removes the ordering hazard
    /// entirely.
    /// </remarks>
    internal Func<string?>? TenantIdAccessor { get; set; }

    /// <summary>
    /// Gets the tenant this context is currently scoped to, or <see langword="null"/> when no
    /// tenant is resolved, in which case the <c>Tenant</c> query filter hides every tenant-owned
    /// row unless the scope is an all-tenants scope (<see cref="IsAllTenantsScope"/>).
    /// </summary>
    public string? CurrentTenantId => TenantIdAccessor?.Invoke();

    /// <summary>
    /// Live accessor for whether the owning scope was declared an all-tenants system scope
    /// (<see cref="Application.Interfaces.ITenantContext.SetAllTenants"/>), wired by the context
    /// factory beside <see cref="TenantIdAccessor"/> and read the same way, at query time.
    /// <see langword="null"/> for a context created outside a scope, which is never an
    /// all-tenants scope.
    /// </summary>
    internal Func<bool>? AllTenantsAccessor { get; set; }

    /// <summary>
    /// Gets a value indicating whether this context reads every tenant's rows because its scope
    /// was declared an all-tenants system scope. When <see langword="false"/> and no tenant is
    /// resolved, the <c>Tenant</c> query filter hides every tenant-owned row.
    /// </summary>
    public bool IsAllTenantsScope => AllTenantsAccessor?.Invoke() ?? false;

    /// <summary>
    /// Live accessor for the ambient context the owning scope runs as (user, roles, tenant,
    /// correlation id), assigned by the scoped <see cref="Factory.DbContextFactory"/> at context
    /// creation and read once per save by
    /// <see cref="Interceptors.DomainEventSaveChangesInterceptor"/> when it writes outbox rows.
    /// </summary>
    /// <remarks>
    /// An accessor rather than an injected service, for the same reason
    /// <see cref="TenantIdAccessor"/> is one. The only provider a context carries is the ROOT
    /// provider (contexts are built by the singleton <c>PhysicalDbContextFactory</c>), and the
    /// interceptor that needs these values is itself a singleton, so neither can reach a scoped
    /// service. The scoped factory is the one component that sits in both worlds, so it is the one
    /// that hands the context a live view. Left null for a context created outside a scope (design
    /// time, a directly-constructed test context), which reads as "nothing captured".
    /// </remarks>
    internal Func<Outbox.OutboxOrigin>? OutboxOriginAccessor { get; set; }

    /// <summary>
    /// Gets the ambient context to stamp on outbox rows written through this context, or the empty
    /// origin when no scope supplied one.
    /// </summary>
    internal Outbox.OutboxOrigin CurrentOutboxOrigin => OutboxOriginAccessor?.Invoke() ?? default;

    /// <summary>
    /// The current user's ID for audit stamps, set before <c>base.SaveChangesAsync</c> and
    /// read by <see cref="AuditSaveChangesInterceptor"/>. When <see langword="null"/>,
    /// the interceptor uses the default value as a sentinel for system-generated entries.
    /// </summary>
    internal UserIdentifierType? CurrentSaveUserId { get; private set; }

    /// <summary>
    /// The name of the soft-delete query filter. Named so that a caller asking to include
    /// soft-deleted rows (<c>ignoreQueryFilters: true</c>) drops exactly this filter and leaves the
    /// tenant filter in force.
    /// </summary>
    internal const string SoftDeleteFilterName = "SoftDelete";

    /// <summary>The name of the tenant query filter, used to keep it out of soft-delete bypasses.</summary>
    internal const string TenantFilterName = "Tenant";

    /// <summary>The shadow-safe name of the tenant discriminator column on every tenant-owned entity.</summary>
    internal const string TenantIdPropertyName = nameof(ITenantEntity.TenantId);

    /// <summary>Column width of <c>TenantId</c>, matching the claim/header values it is fed from.</summary>
    internal const int TenantIdMaxLength = 64;

    /// <summary>Column width of a culture name: the longest name .NET accepts (<c>LOCALE_NAME_MAX_LENGTH</c>).</summary>
    internal const int CultureNameMaxLength = 85;
}
