using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Conventions;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Shared.Identifiers;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

public abstract partial class ApplicationDbContext
{
    /// <inheritdoc />
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        // Register interceptors resolved from DI so that audit stamping and
        // domain event capture/dispatch happen via the EF interceptor pipeline
        // rather than inline in SaveChangesAsync.
        var auditInterceptor = serviceProvider.GetRequiredService<AuditSaveChangesInterceptor>();
        var domainEventInterceptor = serviceProvider.GetRequiredService<DomainEventSaveChangesInterceptor>();

        // Registration order IS execution order, and the tenant interceptor belongs BETWEEN the two:
        // after the audit stamps (it must not run against half-stamped entries) and before the
        // domain-event interceptor serializes outbox rows, so those rows describe an entity whose
        // tenant is already final. GetService, not GetRequiredService: a directly-constructed test
        // or design-time context that never registered it must still build.
        if (serviceProvider.GetService<TenantSaveChangesInterceptor>() is { } tenantInterceptor)
        {
            optionsBuilder.AddInterceptors(auditInterceptor, tenantInterceptor, domainEventInterceptor);
        }
        else
        {
            optionsBuilder.AddInterceptors(auditInterceptor, domainEventInterceptor);
        }

        // After the domain-event interceptor, so the outbox rows it adds are signed too (STRIDE-S-001/T-001).
        // GetService: a context built without AddInfrastructure signs nothing.
        if (serviceProvider.GetService<OriginSigningSaveChangesInterceptor>() is { } originSigningInterceptor)
        {
            optionsBuilder.AddInterceptors(originSigningInterceptor);
        }

        // Registration order IS execution order, and the change trail must run last: it diffs the
        // final values, after the audit stamps are written and after the outbox rows are added.
        // GetService, not GetRequiredService: a host that never calls AddAuditTrail registers no
        // interceptor, and that absence must read as "the trail is off" rather than fail every
        // context construction in the application.
        if (serviceProvider.GetService<AuditTrail.AuditTrailSaveChangesInterceptor>() is { } auditTrailInterceptor)
        {
            optionsBuilder.AddInterceptors(auditTrailInterceptor);
            _auditTrailRegistered = true;
        }

        // The optional tables (see the field's remarks). Relational engines only: Cosmos DB never runs
        // the base OnModelCreating, so a contributor could not change its model and must not split its
        // cache key either. OrderBy is stable, so contributors sharing a phase keep registration order.
        _modelContributors = Engine.Capabilities.IsRelational
            ? [.. serviceProvider.GetServices<IModelContributor>()
                .Where(contributor => contributor.AppliesTo(physicalDataSource))
                .OrderBy(contributor => contributor.Phase)]
            : [];

        // The declared wrapper set changes the model too (ConfigureConventions), so it joins the key.
        StronglyTypedIdModelKey = serviceProvider.GetService<StronglyTypedIdRegistry>() is { } identifiers
            ? StronglyTypedIdModelKeys.GetValue(
                identifiers,
                registry => string.Join('|', registry.IdentifierTypes.Select(type => type.AssemblyQualifiedName)))
            : string.Empty;

        ConfigureSensitiveDataLogging(optionsBuilder);

        // Log, never throw, when a migrations assembly holds no migrations: EF Core 11 raises
        // MigrationsNotFound as an error inside MigrateAsync, where EF Core 10 only logged it. A source
        // whose migrations assembly has none yet (a new module, a test host) must migrate on both
        // framework lines alike, so this pins the EF Core 10 behavior. Inert for Cosmos, which has no
        // migrations.
        optionsBuilder.ConfigureWarnings(w => w.Log(RelationalEventId.MigrationsNotFound));

        // Key EF's model cache by (context type, physical source name, applying model contributors,
        // declared identifier wrappers): the same context class is instantiated once per database, each
        // with a different model, and the contributors and wrappers above change that model too.
        // Without this, the first built model would silently be reused for every database and every
        // contributor combination.
        optionsBuilder.ReplaceService<IModelCacheKeyFactory, DataSourceModelCacheKeyFactory>();

        base.OnConfiguring(optionsBuilder);
    }

    /// <summary>
    /// Lets EF render parameter VALUES into its logs and exception messages, but only when the host
    /// asked for it AND reports the Development environment (see
    /// <see cref="SensitiveDataLoggingGate"/>).
    /// <para>
    /// It sits on the shared base rather than in each engine's context class so the guarantee cannot
    /// hold for SQL Server while a fourth engine quietly leaks. GetService, not GetRequiredService,
    /// for the reason every other resolution here uses it: a design-time or directly-constructed
    /// context registers neither the options nor the environment, and both absences read as "off".
    /// </para>
    /// </summary>
    /// <param name="optionsBuilder">The options builder being configured.</param>
    private void ConfigureSensitiveDataLogging(DbContextOptionsBuilder optionsBuilder)
    {
        if (SensitiveDataLoggingGate.IsEnabled(
                serviceProvider.GetService<IOptions<PersistenceSettings>>()?.Value,
                serviceProvider.GetService<IHostEnvironment>()))
        {
            optionsBuilder.EnableSensitiveDataLogging();
        }
    }

    /// <inheritdoc />
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        base.ConfigureConventions(configurationBuilder);

        // Degrade relationships that cross physical data sources (runs at model finalization,
        // after EF's relationship-discovery conventions). A structural no-op when every entity
        // collapses onto one database (the monolith case).
        var registry = serviceProvider.GetRequiredService<IEntityDataSourceRegistry>();
        configurationBuilder.Conventions.Add(_ => new CrossDataSourceDegradeConvention(DataSourceKey, registry));

        // Unique indexes on soft-deletable entities exclude deleted rows (runs at finalization,
        // after module configurations have declared their indexes), so a soft-deleted row does
        // not block re-creating the "same" record. A hand-authored index filter is kept and extended:
        // the soft-delete clause is appended with AND unless the filter already constrains IsDeleted.
        configurationBuilder.Conventions.Add(_ => new SoftDeleteUniqueIndexConvention(DataSourceKey.Engine));

        // Restrict-by-default delete behavior (runs last of the three finalizing conventions, so it
        // never stamps a relationship the cross-source convention has already removed). A required
        // relationship nobody configured cascades under EF's own default, which deletes children in
        // the database below the aggregate's invariants and below soft delete; this inverts that and
        // records on every foreign key whether its behavior was chosen or inherited.
        configurationBuilder.Conventions.Add(_ => new RestrictDeleteByDefaultConvention(DataSourceKey.Engine));

        // Strongly typed identifiers (ADR-115), opt in. A host that calls AddStronglyTypedIds
        // registers the registry, and every wrapper it declares maps to the primitive it wraps, on
        // every engine, because this runs on the one base context. Absent the service this is a
        // no-op, which is the default posture: the primitive identifier aliases stay the identifier
        // model and no existing entity changes.
        var identifiers = serviceProvider.GetService<StronglyTypedIdRegistry>();
        if (identifiers is not null)
            StronglyTypedIdModelConfiguration.Apply(configurationBuilder, identifiers);
    }

    public override DbSet<TEntity> Set<TEntity>()
        where TEntity : class
        => base.Set<TEntity>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Optional tables mapped BEFORE the entity passes (an auditable contributed entity, such as a
        // stored feature-flag override, a machine client or a webhook subscription), so the
        // soft-delete filter and the concurrency token below see them.
        ApplyModelContributors(modelBuilder, ModelContributorPhase.BeforeEntityPasses);

        ApplySoftDeleteFilters(modelBuilder);
        ApplyTenantFilters(modelBuilder);
        ConfigureConcurrencyTokens(modelBuilder);

        // Configure the outbox table for transactional domain event persistence.
        ConfigureOutbox(modelBuilder, physicalDataSource.Key.Engine);

        // Configure the inbox table for consumer-side idempotency (used when MessageBus:EnableInbox).
        ConfigureInbox(modelBuilder);

        // Configure the internal-command job queue (one table per relational source, like the outbox).
        ConfigureInternalCommands(modelBuilder, physicalDataSource.Key.Engine);

        // Every other optional table (the job store, the change trail, refresh sessions, permission
        // grants, view-as grants, passkeys), which no entity pass may touch.
        ApplyModelContributors(modelBuilder, ModelContributorPhase.AfterEntityPasses);
    }

    /// <summary>
    /// Runs the applying model contributors of one <paramref name="phase"/> against the model being
    /// built, in the order <see cref="OnConfiguring"/> resolved them.
    /// </summary>
    /// <param name="modelBuilder">The model builder being configured.</param>
    /// <param name="phase">The phase whose contributors run now.</param>
    private void ApplyModelContributors(ModelBuilder modelBuilder, ModelContributorPhase phase)
    {
        foreach (var contributor in _modelContributors)
        {
            if (contributor.Phase == phase)
                contributor.Configure(modelBuilder, physicalDataSource.Key.Engine);
        }
    }

    /// <summary>
    /// Discovers and applies the EF entity configurations for the given engine from module
    /// Infrastructure assemblies, filtered to entities whose physical data source matches this
    /// context instance (so each database's model contains only its own entities).
    /// </summary>
    /// <param name="dataSource">The target engine whose configuration interface to match.</param>
    /// <param name="modelBuilder">The model builder to apply configurations to.</param>
    protected void ApplyConfigurationsForEntitiesInContext(DataSource dataSource, ModelBuilder modelBuilder)
    {
        var configType = DataSourceEngines.For(dataSource).EntityConfigurationInterface;

        // The registry derives keys from the same attributes/namespaces as the configurations
        // themselves, so model contents and runtime routing agree by construction. Entities whose
        // configuration is not registered (e.g. one implementing the provider interface directly
        // without the attributed base classes) fall back to the engine's Default source — they are
        // included in the Default model but are not routable via the unit of work (legacy behavior).
        var registry = serviceProvider.GetRequiredService<IEntityDataSourceRegistry>();

        // A configuration declared for one engine can be applied to another engine's model when the
        // host substitutes an unconfigured engine, so it cannot trust its own attribute for SQL text.
        // The effective engine rides on a model annotation for the duration of the pass (Configure
        // runs synchronously inside it) and is removed afterwards, so the finished model and every
        // migration snapshot stay exactly as they were.
        modelBuilder.Model.SetAnnotation(EngineAnnotation, DataSourceKey.Engine);
        try
        {
            foreach (var assembly in assemblyProvider.GetConfigurationAssemblies())
            {
                modelBuilder.ApplyAllConfigurations(
                    serviceProvider,
                    assembly,
                    configType,
                    entityType => registry.TryGetDataSourceKey(entityType.FullName!, out var key)
                        ? key == DataSourceKey
                        : DataSourceKey.Name == DataSourceKey.DefaultName);
            }
        }
        finally
        {
            modelBuilder.Model.RemoveAnnotation(EngineAnnotation);
        }
    }
}
