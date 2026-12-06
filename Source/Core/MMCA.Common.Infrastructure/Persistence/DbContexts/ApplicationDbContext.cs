using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Conventions;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Shared.Identifiers;
using StackExchange.Profiling;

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
public abstract class ApplicationDbContext(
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
    /// Saves all pending changes with auditing and domain event dispatch.
    /// Sets <see cref="CurrentSaveUserId"/> so interceptors can stamp audit fields,
    /// then delegates to <c>base.SaveChangesAsync</c> which triggers the interceptor pipeline.
    /// </summary>
    /// <param name="userId">The current user's ID for audit stamps, or <see langword="null"/> for system operations.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of state entries written to the database.</returns>
    public async Task<int> SaveChangesAsync(UserIdentifierType? userId, CancellationToken cancellationToken = default)
    {
        using var step = MiniProfiler.Current?.Step("MMCA.Common.Infrastructure.ApplicationDbContext: SaveChangesAsync");
        CurrentSaveUserId = userId;
        try
        {
            return await base.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Reset so a later plain base.SaveChangesAsync on this instance (e.g. an internal
            // outbox write) cannot silently reuse the previous caller's identity for its stamps.
            CurrentSaveUserId = null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs change detection once per save (see <see cref="DetectChangesOnce"/>). When the change trail
    /// is on and the save inserts an audited row whose key the database assigns, and no transaction is
    /// open, the save runs inside a transaction of its own (see <see cref="SaveWithKeyFixUpTransactionAsync"/>),
    /// so the trail row's key fix-up commits with the data it describes.
    /// </remarks>
    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        using var detection = DetectChangesOnce();

        if (NeedsKeyFixUpTransaction())
            return await SaveWithKeyFixUpTransactionAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);

        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronous counterpart of <see cref="SaveChangesAsync(UserIdentifierType?, CancellationToken)"/>:
    /// stamps audit fields with <paramref name="userId"/> through the same interceptor pipeline.
    /// The sync path cannot dispatch events in-process; captured events are delivered by the
    /// outbox processor instead (see <see cref="DomainEventSaveChangesInterceptor"/>).
    /// </summary>
    /// <param name="userId">The current user's ID for audit stamps, or <see langword="null"/> for system operations.</param>
    /// <returns>The number of state entries written to the database.</returns>
    public int SaveChanges(UserIdentifierType? userId)
    {
        CurrentSaveUserId = userId;
        try
        {
            return base.SaveChanges();
        }
        finally
        {
            CurrentSaveUserId = null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs change detection once per save, and opens a transaction for the change trail's key fix-up
    /// exactly as the asynchronous overload does.
    /// </remarks>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        using var detection = DetectChangesOnce();

        if (NeedsKeyFixUpTransaction())
            return SaveWithKeyFixUpTransaction(acceptAllChangesOnSuccess);

        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <summary>
    /// Whether this save must open its own transaction so the change trail's store-generated-key
    /// fix-up (one statement AFTER the insert) commits atomically with the insert. Only when the trail
    /// is registered, the engine is relational, nobody already opened a transaction (an
    /// <c>ITransactional</c> command, an explicit one, or an ambient <c>TransactionScope</c>, all of
    /// which the fix-up simply joins), the caller has not switched automatic transactions off, and an
    /// audited insert really has a temporary key. Every other save keeps EF's own implicit transaction
    /// and costs nothing extra.
    /// </summary>
    private bool NeedsKeyFixUpTransaction() =>
        _auditTrailRegistered
        && Engine.Capabilities.IsRelational
        && Database.CurrentTransaction is null
        && System.Transactions.Transaction.Current is null
        && Database.AutoTransactionBehavior != AutoTransactionBehavior.Never
        && AuditTrail.AuditTrailSaveChangesInterceptor.HasPendingGeneratedKeys(this);

    /// <summary>
    /// Saves inside a transaction opened INSIDE the execution strategy (a retrying strategy, SQL
    /// Server's included, refuses a user-initiated transaction opened outside it), with acceptance
    /// deferred until the commit succeeds, the shape EF documents for a retriable unit: a transient
    /// failure of the insert or the fix-up rolls the attempt back and the strategy re-runs it against
    /// changes still pending.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The commit itself is never retried, for the reason <see cref="Factory.DbContextFactory.ExecuteInTransactionAsync{TResult}"/>
    /// gives: its outcome is unknowable, and re-running a possibly-durable insert duplicates it. A
    /// commit failure surfaces as <see cref="Factory.TransactionCommitAmbiguousException"/>, thrown
    /// past the strategy so it cannot re-enter. In-process event dispatch deferred by the open
    /// transaction is flushed only after a successful commit and dropped otherwise.
    /// </para>
    /// <para>
    /// Every failure re-arms the change trail's discard of its staged rows
    /// (<see cref="AuditTrail.AuditTrailSaveChangesInterceptor.MarkCaptureAbandoned"/>), so a retry,
    /// or the caller's next save, writes each trail row once.
    /// </para>
    /// </remarks>
    private async Task<int> SaveWithKeyFixUpTransactionAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
    {
        Factory.TransactionCommitAmbiguousException? commitFailure = null;
        var strategy = Database.CreateExecutionStrategy();

        var saved = await strategy.ExecuteAsync(
            async ct =>
            {
                var transaction = await Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                int count;
                try
                {
                    count = await base.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Disposing rolls back. Best-effort, so the strategy judges retriability on the
                    // save's own error, never on a rollback that failed because of it.
                    AbandonKeyFixUpAttempt();
                    await DisposeBestEffortAsync(transaction).ConfigureAwait(false);
                    throw;
                }

                commitFailure = await TryCommitAsync(transaction, ct).ConfigureAwait(false);
                await DisposeBestEffortAsync(transaction).ConfigureAwait(false);
                return count;
            },
            cancellationToken).ConfigureAwait(false);

        if (commitFailure is not null)
            throw commitFailure;

        if (acceptAllChangesOnSuccess)
            ChangeTracker.AcceptAllChanges();

        await DomainEventSaveChangesInterceptor.FlushDeferredAsync(this, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    /// <summary>Synchronous counterpart of <see cref="SaveWithKeyFixUpTransactionAsync"/>.</summary>
    private int SaveWithKeyFixUpTransaction(bool acceptAllChangesOnSuccess)
    {
        Factory.TransactionCommitAmbiguousException? commitFailure = null;
        var strategy = Database.CreateExecutionStrategy();

        var saved = strategy.Execute(() =>
        {
            var transaction = Database.BeginTransaction();
            int count;
            try
            {
                count = base.SaveChanges(acceptAllChangesOnSuccess: false);
            }
            catch
            {
                AbandonKeyFixUpAttempt();
                DisposeBestEffort(transaction);
                throw;
            }

            commitFailure = TryCommit(transaction);
            DisposeBestEffort(transaction);
            return count;
        });

        if (commitFailure is not null)
            throw commitFailure;

        if (acceptAllChangesOnSuccess)
            ChangeTracker.AcceptAllChanges();

        // The synchronous path dispatches nothing in-process (see DomainEventSaveChangesInterceptor),
        // so there is no deferred work to flush.
        return saved;
    }

    /// <summary>
    /// Commits the fix-up transaction, turning a failure into the ambiguity it is rather than letting
    /// the execution strategy see a retriable error.
    /// </summary>
    private async Task<Factory.TransactionCommitAmbiguousException?> TryCommitAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
#pragma warning disable CA1031 // Any commit failure becomes a TransactionCommitAmbiguousException, never a retry
        catch (Exception ex)
#pragma warning restore CA1031
        {
            AbandonKeyFixUpAttempt();
            return new Factory.TransactionCommitAmbiguousException(ex, [], DataSourceKey.ToString(), []);
        }
    }

    /// <summary>Synchronous counterpart of <see cref="TryCommitAsync"/>.</summary>
    private Factory.TransactionCommitAmbiguousException? TryCommit(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try
        {
            transaction.Commit();
            return null;
        }
#pragma warning disable CA1031 // Any commit failure becomes a TransactionCommitAmbiguousException, never a retry
        catch (Exception ex)
#pragma warning restore CA1031
        {
            AbandonKeyFixUpAttempt();
            return new Factory.TransactionCommitAmbiguousException(ex, [], DataSourceKey.ToString(), []);
        }
    }

    /// <summary>
    /// Ends the fix-up transaction without letting a failure escape: after a failed save it is the
    /// rollback, which may fail for the same reason the save did, and after the commit there is
    /// nothing left to undo. Either way the error that matters has already been reported.
    /// </summary>
    private static async Task DisposeBestEffortAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A failed rollback or dispose leaves nothing to recover; the save's own outcome is the one reported
        catch
#pragma warning restore CA1031
        {
            // The server ends an abandoned transaction when the connection is reclaimed.
        }
    }

    /// <summary>Synchronous counterpart of <see cref="DisposeBestEffortAsync"/>.</summary>
    private static void DisposeBestEffort(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try
        {
            transaction.Dispose();
        }
#pragma warning disable CA1031 // A failed rollback or dispose leaves nothing to recover; the save's own outcome is the one reported
        catch
#pragma warning restore CA1031
        {
            // The server ends an abandoned transaction when the connection is reclaimed.
        }
    }

    /// <summary>
    /// Forgets what a failed attempt owed: its deferred in-process dispatch (the rows it described
    /// rolled back or may not exist) and the trail rows it staged (re-armed for discard).
    /// </summary>
    private void AbandonKeyFixUpAttempt()
    {
        DomainEventSaveChangesInterceptor.DropDeferred(this);
        AuditTrail.AuditTrailSaveChangesInterceptor.MarkCaptureAbandoned(this);
    }

    /// <summary>
    /// Runs change detection once, then suppresses automatic detection for the rest of the save.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ChangeTracker.Entries&lt;T&gt;()</c> triggers a full <c>DetectChanges</c> on every call and
    /// memoizes nothing. Up to four interceptors scan the tracker from <c>SavingChanges</c> (audit,
    /// tenant, domain-event and change-trail:
    /// <see cref="Interceptors.AuditSaveChangesInterceptor"/> over <c>IAuditableEntity</c>,
    /// <see cref="Interceptors.TenantSaveChangesInterceptor"/> over <c>ITenantEntity</c>,
    /// <see cref="Interceptors.DomainEventSaveChangesInterceptor"/> over <c>IAggregateRoot</c>, and
    /// <see cref="AuditTrail.AuditTrailSaveChangesInterceptor"/> over every entry), and EF then
    /// detects again on its own before building the save. A save therefore paid one
    /// O(tracked entities x properties) snapshot comparison per scan, plus EF's own, where one suffices.
    /// </para>
    /// <para>
    /// Detecting up front and suppressing the rest is safe because everything the interceptors do
    /// afterwards bypasses detection anyway: the audit interceptor writes through
    /// <c>entry.Property(...).CurrentValue</c>, and the domain-event interceptor adds outbox rows
    /// through <c>Add</c>. Both take effect immediately on the entry. The previous setting is
    /// restored on the way out, so a caller that had already disabled auto-detect keeps its choice
    /// and never gets an unexpected detection pass.
    /// </para>
    /// </remarks>
    private DetectChangesScope DetectChangesOnce()
    {
        var previous = ChangeTracker.AutoDetectChangesEnabled;
        if (previous)
            ChangeTracker.DetectChanges();

        ChangeTracker.AutoDetectChangesEnabled = false;
        return new DetectChangesScope(ChangeTracker, previous);
    }

    private readonly struct DetectChangesScope(ChangeTracker changeTracker, bool previousSetting) : IDisposable
    {
        public void Dispose() => changeTracker.AutoDetectChangesEnabled = previousSetting;
    }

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
    /// Applies a global soft-delete query filter to every non-owned <see cref="IAuditableEntity"/>.
    /// Uses expression trees because the entity type is only known at runtime.
    /// Owned types are excluded — they inherit the filter from their parent entity.
    /// Extracted as a protected method so data-source-specific contexts (e.g. Cosmos) can
    /// apply soft-delete filters independently of the full <see cref="OnModelCreating"/> pipeline.
    /// </summary>
    protected static void ApplySoftDeleteFilters(ModelBuilder modelBuilder)
    {
        foreach (var clrType in modelBuilder.Model.GetEntityTypes()
            .Where(et => typeof(IAuditableEntity).IsAssignableFrom(et.ClrType) && !et.IsOwned())
            .Select(et => et.ClrType))
        {
            var parameter = Expression.Parameter(clrType, "e");
            var property = Expression.Property(parameter, nameof(IAuditableEntity.IsDeleted));
            var filter = Expression.Lambda(
                Expression.Equal(property, Expression.Constant(false)),
                parameter
            );
            modelBuilder.Entity(clrType).HasQueryFilter(SoftDeleteFilterName, filter);
        }
    }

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

    /// <summary>
    /// Configures the tenant column and applies the named <c>Tenant</c> global query filter to every
    /// non-owned <see cref="ITenantEntity"/>. Owned types are excluded: they inherit their parent's
    /// filter, exactly as they do for soft delete.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two named filters, composed by EF.</b> This one sits beside <c>SoftDelete</c>; EF combines
    /// named filters with AND, so a tenant-owned soft-deletable entity is filtered on both without
    /// either filter knowing about the other, and <c>IgnoreQueryFilters(["SoftDelete"])</c> can drop
    /// one without dropping the other. The supporting index follows the composition: a tenant entity
    /// that is also an <see cref="IAuditableEntity"/> gets <c>(TenantId, IsDeleted)</c>, matching the
    /// AND-composed predicate every read carries, while a tenant-only entity keeps
    /// <c>(TenantId)</c>.
    /// </para>
    /// <para>
    /// <b>One model serves every tenant.</b> The filter body embeds this context instance as a
    /// constant typed as the context; EF rewrites context-typed constants to the executing context
    /// at query compile time and lifts <see cref="CurrentTenantId"/> and <see cref="IsAllTenantsScope"/>
    /// into SQL parameters. The model cache is keyed by context type, physical source name and the
    /// host-fixed contributor and identifier sets, never by tenant, so two scopes on two tenants, and a system scope beside them, share one compiled model and still
    /// read the rows each is entitled to.
    /// </para>
    /// <para>
    /// <b>A null tenant sees nothing.</b> The filter is
    /// <c>IsAllTenantsScope || TenantId == CurrentTenantId</c>, and a required <c>TenantId</c>
    /// never equals null, so a scope that resolved no tenant reads no tenant-owned rows. Seeing
    /// every tenant takes an explicit
    /// <see cref="Application.Interfaces.ITenantContext.SetAllTenants"/> on the scope: an
    /// unauthenticated request that simply carried no tenant can never widen itself to every
    /// tenant's data.
    /// </para>
    /// </remarks>
    /// <param name="modelBuilder">The model builder to apply the filter to.</param>
    protected void ApplyTenantFilters(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        // The tenant value is read off THIS context at query time. Typed as ApplicationDbContext so
        // EF's context-constant rewrite matches (it tests assignability from the executing context's
        // runtime type, which is always a subclass of this one).
        var contextConstant = Expression.Constant(this, typeof(ApplicationDbContext));
        var currentTenant = Expression.Property(contextConstant, nameof(CurrentTenantId));
        var allTenants = Expression.Property(contextConstant, nameof(IsAllTenantsScope));

        foreach (var clrType in modelBuilder.Model.GetEntityTypes()
            .Where(et => typeof(ITenantEntity).IsAssignableFrom(et.ClrType) && !et.IsOwned())
            .Select(et => et.ClrType))
        {
            var entity = modelBuilder.Entity(clrType);

            entity.Property(TenantIdPropertyName)
                .IsRequired()
                .HasMaxLength(TenantIdMaxLength)
                .IsUnicode(false);

            // Every tenant-scoped read carries "TenantId = @tenant" as its leading predicate, so the
            // column that answers it must be indexed or shared-schema tenancy degrades into a scan
            // per query. When the entity is ALSO soft-deletable, EF composes the two named filters
            // with AND and every read carries "TenantId = @tenant AND IsDeleted = 0": the index is
            // widened to (TenantId, IsDeleted) so it matches that composed predicate rather than
            // handing back the deleted rows for the server to discard afterwards. A tenant entity
            // that is not auditable has no second conjunct, so it keeps the single-column index.
            if (Engine.Capabilities.IsRelational)
            {
                if (typeof(IAuditableEntity).IsAssignableFrom(clrType))
                {
                    entity.HasIndex(TenantIdPropertyName, nameof(IAuditableEntity.IsDeleted));
                }
                else
                {
                    entity.HasIndex(TenantIdPropertyName);
                }
            }

            var parameter = Expression.Parameter(clrType, "e");

            // EF.Property rather than a CLR member access: it works for an explicitly implemented
            // interface member and for a shadow property, and translates identically otherwise.
            var tenantOfEntity = Expression.Call(
                typeof(EF),
                nameof(EF.Property),
                [typeof(string)],
                parameter,
                Expression.Constant(TenantIdPropertyName));

            var filter = Expression.Lambda(
                Expression.OrElse(
                    allTenants,
                    Expression.Equal(tenantOfEntity, currentTenant)),
                parameter);

            entity.HasQueryFilter(TenantFilterName, filter);
        }
    }

    /// <summary>
    /// Configures the <c>RowVersion</c> property as an optimistic concurrency token on every
    /// non-owned entity type that inherits from <see cref="AuditableBaseEntity{TId}"/>.
    /// An engine with a store-generated row version (<see cref="RowVersionStrategy.StoreGenerated"/>,
    /// SQL Server's <c>rowversion</c>) maps it as database-generated; the other relational engines
    /// (PostgreSQL, SQLite) have no equivalent server-generated type, so the property is mapped as a
    /// plain concurrency token there and <see cref="Interceptors.AuditSaveChangesInterceptor"/>
    /// manages it, writing a fresh value on every insert and update so the UPDATE's WHERE clause
    /// actually detects a concurrent writer. EF Core automatically includes the token in
    /// UPDATE/DELETE WHERE clauses and throws
    /// <see cref="Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException"/> on conflicts.
    /// </summary>
    protected void ConfigureConcurrencyTokens(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        var storeGeneratedRowVersion = Engine.Capabilities.RowVersion == RowVersionStrategy.StoreGenerated;

        foreach (var entityType in modelBuilder.Model.GetEntityTypes()
            .Where(et => typeof(IAuditableEntity).IsAssignableFrom(et.ClrType) && !et.IsOwned()))
        {
            var property = modelBuilder.Entity(entityType.ClrType)
                .Property(nameof(AuditableBaseEntity<>.RowVersion));

            if (storeGeneratedRowVersion)
            {
                property.IsRowVersion();
            }
            else
            {
                property.IsConcurrencyToken();
            }
        }
    }

    /// <summary>
    /// Quotes one column name the way <paramref name="engine"/> expects inside a filtered-index
    /// predicate (<see cref="IDataSourceEngine.QuoteColumn"/>): brackets on SQL Server, SQL-standard
    /// double quotes on PostgreSQL and SQLite.
    /// </summary>
    /// <param name="engine">The engine of the model being built.</param>
    /// <param name="column">The column name to quote.</param>
    /// <returns>The quoted identifier.</returns>
    private static string QuoteColumn(DataSource engine, string column) =>
        SoftDeleteFilterSql.QuoteColumn(engine, column);

    /// <summary>
    /// Declares the non-key columns an index carries along (SQL Server <c>INCLUDE</c>, PostgreSQL
    /// <c>INCLUDE</c>). Both providers expose an <c>IncludeProperties</c> extension with the same
    /// signature, so calling it unqualified is ambiguous once both are referenced; the engine of the
    /// model being built picks its own (<see cref="IDataSourceEngine.IncludeColumns"/>).
    /// </summary>
    /// <param name="engine">The engine of the model being built.</param>
    /// <param name="index">The index being configured.</param>
    /// <param name="propertyNames">The names of the columns to include.</param>
    /// <returns>The same index builder, for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Every engine other than PostgreSQL keeps the SQL Server annotation it has always been given,
    /// SQLite included: the SQLite provider ignores it, so the model it produces is unchanged.
    /// </para>
    /// <para>
    /// Deliberately the NON-generic overload, taking property names rather than a selector, so one
    /// helper serves every entity type. The annotation both overloads write is the same list of
    /// column names.
    /// </para>
    /// </remarks>
    private static IndexBuilder IncludeColumns(
        DataSource engine,
        IndexBuilder index,
        params string[] propertyNames) =>
        DataSourceEngines.For(engine).IncludeColumns(index, propertyNames);

    /// <summary>
    /// Configures the <see cref="OutboxMessage"/> entity in the model. Called from
    /// <see cref="OnModelCreating"/> so all relational providers include the outbox table.
    /// Cosmos DB overrides <see cref="OnModelCreating"/> and skips this configuration.
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="engine">
    /// The engine of the model being built. Only the three partial-index predicates below (for
    /// identifier quoting) and the included columns (for the provider annotation) depend on it; the
    /// columns, indexes and index names are the same on every relational engine.
    /// </param>
    private static void ConfigureOutbox(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            var processedOn = QuoteColumn(engine, nameof(OutboxMessage.ProcessedOn));
            var orderingKey = QuoteColumn(engine, nameof(OutboxMessage.OrderingKey));

            entity.ToTable("OutboxMessages", "dbo");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EventType).IsRequired().HasMaxLength(500).IsUnicode(false);
            entity.Property(e => e.Payload).IsRequired();
            entity.Property(e => e.LastError).HasMaxLength(4000);
            entity.Property(e => e.TraceId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.SpanId).HasMaxLength(64).IsUnicode(false);

            // The explicit dead-letter state (G4-3). Both nullable, so adding them is expand-only
            // (ADR-057); the reason is a short metric-style code, never free text.
            entity.Property(e => e.DeadLetteredOn);
            entity.Property(e => e.DeadLetterReason).HasMaxLength(256).IsUnicode(false);

            // The request's sampling decision (W3C trace flags), nullable so the column is
            // expand-only (ADR-057): a row written before it existed reads as not sampled. tinyint on
            // SQL Server, smallint on PostgreSQL, INTEGER on SQLite. Same on InternalCommands below.
            entity.Property(e => e.TraceFlags);
            entity.Property(e => e.OrderingKey).HasMaxLength(200).IsUnicode(false);

            // The captured ambient context, restored around delivery. Same widths and unicode
            // settings as the InternalCommands columns below: the two hops carry the same five
            // values, and a shape that differed between them would be a migration hazard rather
            // than a design choice. Every column is nullable, so adding them is expand-only
            // (ADR-057) and rows written before they existed keep reading back as "nothing captured".
            entity.Property(e => e.TenantId).HasMaxLength(TenantIdMaxLength).IsUnicode(false);
            entity.Property(e => e.UserRoles).HasMaxLength(512).IsUnicode(false);
            entity.Property(e => e.CorrelationId).HasMaxLength(64).IsUnicode(false);

            // Unbounded (nvarchar(max) on SQL Server) on purpose: permission claims are carried in
            // full, because a truncated list would deny deferred work the inline request was allowed
            // to run. Same mapping on InternalCommands below.
            entity.Property(e => e.UserPermissions);

            // Poll path (OutboxProcessor): pending rows, oldest first. The processor also filters on
            // DeadLetteredOn and LockedUntil, so both ride along as included columns; without them
            // every candidate row the index returns costs a key lookup back into the table.
            IncludeColumns(
                    engine,
                    entity.HasIndex(e => new { e.ProcessedOn, e.OccurredOn }),
                    nameof(OutboxMessage.DeadLetteredOn),
                    nameof(OutboxMessage.LockedUntil))
                  .HasFilter($"{processedOn} IS NULL")
                  .HasDatabaseName("IX_OutboxMessages_Pending");

            // Retention path (OutboxCleanupService): processed rows older than the cutoff. The pending
            // index above deliberately excludes exactly these rows, so without this one the six-hourly
            // sweep scans the largest partition of the table.
            entity.HasIndex(e => e.ProcessedOn)
                  .HasFilter($"{processedOn} IS NOT NULL")
                  .HasDatabaseName("IX_OutboxMessages_Processed");

            // Ordering path (OutboxProcessor's claim predicate): for every keyed row the claim asks
            // whether an EARLIER unprocessed row shares its key, once per candidate row. Without an
            // index seekable by (OrderingKey, OccurredOn) that question is a scan of the pending
            // partition per row. Filtered to keyed pending rows only, so hosts that never declare an
            // ordering key carry an empty index.
            IncludeColumns(
                    engine,
                    entity.HasIndex(e => new { e.OrderingKey, e.OccurredOn }),
                    nameof(OutboxMessage.DeadLetteredOn))
                  .HasFilter($"{orderingKey} IS NOT NULL AND {processedOn} IS NULL")
                  .HasDatabaseName("IX_OutboxMessages_Ordering");
        });

    /// <summary>
    /// Configures the <see cref="InboxMessage"/> entity (consumer-side idempotency). Called from
    /// <see cref="OnModelCreating"/> so all relational providers include the inbox table; Cosmos
    /// overrides <see cref="OnModelCreating"/> and skips this configuration.
    /// </summary>
    private static void ConfigureInbox(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<InboxMessage>(entity =>
        {
            entity.ToTable("InboxMessages", "dbo");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EventType).IsRequired().HasMaxLength(500).IsUnicode(false);

            // The handler half of the key (ADR-021). Defaulted to '' in the database so the migration
            // that adds it backfills every existing row with the legacy value, which reads as "every
            // handler of this message already ran": exactly what a message-wide row meant.
            entity.Property(e => e.Consumer)
                  .IsRequired()
                  .HasMaxLength(InboxConsumerNameAttribute.MaxLength)
                  .IsUnicode(false)
                  .HasDefaultValue(string.Empty);

            // One row per (message, handler). Unique on the pair, never on MessageId alone: a
            // MessageId-only unique index would reject the second handler's row. The leading
            // MessageId column still serves the per-message lookups.
            entity.HasIndex(e => new { e.MessageId, e.Consumer })
                  .IsUnique()
                  .HasDatabaseName("IX_InboxMessages_MessageId_Consumer");

            // Retention path (OutboxCleanupService.PurgeInbox): the unique index above leads with
            // MessageId, so the age-based purge had nothing to seek and scanned the table.
            entity.HasIndex(e => e.ProcessedOn)
                  .HasDatabaseName("IX_InboxMessages_ProcessedOn");
        });

    /// <summary>
    /// Configures the <see cref="InternalCommandMessage"/> entity (the deferred-work job queue).
    /// Mapped into EVERY relational source, exactly like the outbox and for the same reason: a
    /// scheduled row must commit in the same transaction as the aggregate change that asked for it,
    /// and a transaction does not span databases. Ungated, so flipping
    /// <c>InternalCommands:Enabled</c> is never a migration. Cosmos DB never reaches this method (it
    /// overrides <see cref="OnModelCreating"/>).
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="engine">
    /// The engine of the model being built. Only the three partial-index predicates below (for
    /// identifier quoting) and the included columns (for the provider annotation) depend on it; the
    /// columns, indexes and index names are the same on every relational engine (the outbox's
    /// treatment, ADR-113).
    /// </param>
    private static void ConfigureInternalCommands(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.Entity<InternalCommandMessage>(entity =>
        {
            var processedOn = QuoteColumn(engine, nameof(InternalCommandMessage.ProcessedOn));
            var deadLetteredOn = QuoteColumn(engine, nameof(InternalCommandMessage.DeadLetteredOn));

            entity.ToTable("InternalCommands", "dbo");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CommandType).IsRequired().HasMaxLength(500).IsUnicode(false);
            entity.Property(e => e.Payload).IsRequired();
            entity.Property(e => e.LastError).HasMaxLength(4000);
            entity.Property(e => e.CorrelationId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.TraceId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.SpanId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.TraceFlags);
            entity.Property(e => e.UserRoles).HasMaxLength(512).IsUnicode(false);
            entity.Property(e => e.UserPermissions);
            entity.Property(e => e.TenantId).HasMaxLength(TenantIdMaxLength).IsUnicode(false);

            // Claim path (InternalCommandProcessor): runnable rows, earliest scheduled first. The
            // poll filters on ClaimedUntil and reads Attempts, so both ride along as included columns;
            // without them every candidate row the index returns costs a key lookup back into the
            // table. Filtered to rows that are neither completed nor abandoned, which is the only
            // partition the poll ever reads.
            IncludeColumns(
                    engine,
                    entity.HasIndex(e => e.ScheduledOn),
                    nameof(InternalCommandMessage.Attempts),
                    nameof(InternalCommandMessage.ClaimedUntil))
                  .HasFilter($"{processedOn} IS NULL AND {deadLetteredOn} IS NULL")
                  .HasDatabaseName("IX_InternalCommands_Pending");

            // Retention path (InternalCommandCleanupService): completed rows older than the cutoff.
            // The pending index above deliberately excludes exactly these rows, so without this one
            // the six-hourly sweep scans the largest partition of the table.
            entity.HasIndex(e => e.ProcessedOn)
                  .HasFilter($"{processedOn} IS NOT NULL")
                  .HasDatabaseName("IX_InternalCommands_Processed");

            // Operator path (InternalCommandAdministration) plus the dead-letter retention sweep.
            entity.HasIndex(e => e.DeadLetteredOn)
                  .HasFilter($"{deadLetteredOn} IS NOT NULL")
                  .HasDatabaseName("IX_InternalCommands_DeadLettered");
        });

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
