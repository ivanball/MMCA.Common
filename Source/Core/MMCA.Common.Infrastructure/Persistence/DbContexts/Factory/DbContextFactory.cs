using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

/// <summary>
/// Creates and caches <see cref="ApplicationDbContext"/> instances per physical
/// <see cref="DataSourceKey"/> (engine + database). Each physical source yields at most one
/// context per scope; subsequent calls return the cached instance.
/// Saving is <see cref="UnitOfWorkSaver"/>'s job and transactions are <see cref="TransactionRunner"/>'s;
/// the contexts they work on are the shared <see cref="ScopedContextSet"/>.
/// <para>
/// Under database-per-tenant it is also the routing point: a source the current tenant declares an
/// override for is created against that tenant's connection string, keeping the same
/// <see cref="DataSourceKey"/> so EF still compiles one model per source across every tenant.
/// </para>
/// </summary>
/// <param name="physicalDbContextFactory">Creates the raw contexts.</param>
/// <param name="entityDataSourceRegistry">Registry enumerating the physical sources in use.</param>
/// <param name="dataSourceResolver">Resolves connection information per physical source.</param>
/// <param name="currentUserService">Supplies the user id used for audit stamps on save.</param>
/// <param name="tenantContext">
/// The scope's tenant. Read live by every context this factory creates; a container that never
/// adopts tenancy still resolves it, and its <c>TenantId</c> is simply never set.
/// </param>
/// <param name="tenancySettings">
/// Bound tenancy configuration, consulted only for per-tenant connection overrides.
/// </param>
/// <param name="correlationContext">
/// The scope's correlation id, captured onto every outbox row written through a context this
/// factory creates. Defaulted, so a container that never registered one (a bare test provider)
/// still constructs the factory and simply stores no correlation id.
/// </param>
public sealed partial class DbContextFactory(
    IPhysicalDbContextFactory physicalDbContextFactory,
    IEntityDataSourceRegistry entityDataSourceRegistry,
    IDataSourceResolver dataSourceResolver,
    ICurrentUserService currentUserService,
    ITenantContext tenantContext,
    IOptions<TenancySettings> tenancySettings,
    ICorrelationContext? correlationContext = null
) : IDbContextFactory
{
    private readonly IPhysicalDbContextFactory _physicalDbContextFactory = physicalDbContextFactory ?? throw new ArgumentNullException(nameof(physicalDbContextFactory));
    private readonly IEntityDataSourceRegistry _entityDataSourceRegistry = entityDataSourceRegistry ?? throw new ArgumentNullException(nameof(entityDataSourceRegistry));
    private readonly IDataSourceResolver _dataSourceResolver = dataSourceResolver ?? throw new ArgumentNullException(nameof(dataSourceResolver));
    private readonly ICurrentUserService _currentUserService = currentUserService ?? throw new ArgumentNullException(nameof(currentUserService));

    private readonly ScopedContextSet _contexts = new();

    /// <summary>
    /// The tenant each per-tenant-routed context was created for. Only sources the tenant actually
    /// overrides appear here: everything else is shared and needs no guard, because the query filter
    /// and the save interceptor already scope it.
    /// </summary>
    private readonly Dictionary<DataSourceKey, string?> _routedContextTenants = [];

    private volatile bool _disposed;

    /// <summary>Gets whether the scope has a transaction open that every context it creates joins.</summary>
    internal bool IsInTransaction => _contexts.TransactionActive;

    private UnitOfWorkSaver Saver => field ??= new(_contexts, _currentUserService);

    private TransactionRunner Transactions => field ??= new(_contexts, Saver);

    /// <inheritdoc />
    public ApplicationDbContext GetDbContext(DataSourceKey dataSourceKey)
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(DbContextFactory));

        var context = _contexts.Find(dataSourceKey);
        if (context is null)
        {
            var tenantOverride = ResolveTenantOverride(dataSourceKey);
            context = tenantOverride is null
                ? _physicalDbContextFactory.Create(dataSourceKey)
                : _physicalDbContextFactory.Create(dataSourceKey, tenantOverride);

            _contexts.Add(dataSourceKey, context);

            if (tenantOverride is not null)
                _routedContextTenants[dataSourceKey] = tenantContext.TenantId;

            AttachScopeAccessors(context);

            // Enlist late-created contexts in the active transaction so that all
            // persistence within a transactional command shares the same boundary. This one start
            // blocks while it waits for a connection: the method is synchronous by contract, and the
            // transaction has to exist before the caller builds its first command on the context. It
            // concerns only a source first touched inside the unit; TransactionRunner starts the
            // transactions of the contexts that exist by then, and of the first one, asynchronously.
            if (_contexts.TransactionActive && ScopedContextSet.SupportsTransactions(context))
                context.Database.BeginTransaction();
        }
        else
        {
            // A routed context is bound to one tenant's database; hand it back only to that tenant.
            GuardRoutedTenantUnchanged(dataSourceKey);

            // And a shared context created before the tenant resolved must not be handed to a
            // tenant that overrides this source.
            GuardSharedContextNotRoutable(dataSourceKey);
        }

        return context;
    }

    /// <summary>
    /// Gives a freshly created context a live view of the scope it belongs to: the tenant it runs
    /// as, and the ambient context its outbox rows must carry. Accessors, not copied values: the
    /// context can be created before the request's tenant or principal is resolved, and both the
    /// query filter and the outbox capture must read the answer that holds at query and save time
    /// rather than at construction time.
    /// </summary>
    /// <remarks>
    /// Written as a method taking a non-nullable parameter, and null-guarding inside, so the null
    /// tolerance a test double needs (a mocked physical factory can hand back no context at all)
    /// does not leak a maybe-null flow state back into the caller.
    /// </remarks>
    private void AttachScopeAccessors(ApplicationDbContext context)
    {
        if (context is null)
            return;

        context.TenantIdAccessor = () => tenantContext.TenantId;
        context.AllTenantsAccessor = () => tenantContext.IsAllTenants;

        // Invoked once per save that writes outbox rows, not once per row: the interceptor reads it
        // before its capture loop, so flattening the role claims costs one pass per save.
        context.OutboxOriginAccessor = () => new OutboxOrigin(
            _currentUserService.UserId,
            AmbientOrigin.FlattenRoles(_currentUserService.Roles),
            AmbientOrigin.FlattenPermissions(_currentUserService.User),
            tenantContext.TenantId,
            correlationContext?.CorrelationId);
    }

    /// <summary>
    /// The tenant's own connection information for one source, or <see langword="null"/> when this
    /// source stays shared. The clone keeps the ORIGINAL <see cref="DataSourceKey"/>: the key is
    /// what EF's model cache is keyed on, so replacing only the connection string is what lets one
    /// compiled model serve every tenant's database.
    /// </summary>
    private PhysicalDataSource? ResolveTenantOverride(DataSourceKey dataSourceKey)
    {
        if (tenantContext.TenantId is not { } tenantId
            || tenancySettings.Value is not { } settings
            || !settings.Tenants.TryGetValue(tenantId, out var tenant)
            || !tenant.DataSources.TryGetValue(dataSourceKey.Name, out var over))
        {
            return null;
        }

        var connectionString = TenancySettingsValidator.ConnectionStringFor(dataSourceKey.Engine, over);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            // The tenant overrides this source on a different engine only; this one stays shared.
            return null;
        }

        var shared = _dataSourceResolver.GetPhysical(dataSourceKey);
        return shared with
        {
            ConnectionString = connectionString,
            CosmosDatabaseName = string.IsNullOrWhiteSpace(over.CosmosDatabaseName)
                ? shared.CosmosDatabaseName
                : over.CosmosDatabaseName,
        };
    }

    /// <summary>
    /// Refuses to hand back a per-tenant-routed context after the scope's tenant changed. The
    /// cached context is bound to one physical database, so serving it to a second tenant would
    /// read and write the first tenant's data with the second tenant's filter value: the one
    /// failure mode database-per-tenant exists to make impossible.
    /// </summary>
    private void GuardRoutedTenantUnchanged(DataSourceKey dataSourceKey)
    {
        if (!_routedContextTenants.TryGetValue(dataSourceKey, out var creationTenant))
            return;

        var current = tenantContext.TenantId;
        if (string.Equals(creationTenant, current, StringComparison.Ordinal))
            return;

        throw new InvalidOperationException(string.Format(
            CultureInfo.InvariantCulture,
            "The context for \"{0}\" was created for tenant \"{1}\" but this scope's tenant is now \"{2}\". "
            + "A per-tenant data source is bound to one database for the life of the scope; "
            + "use a fresh scope per tenant.",
            dataSourceKey,
            creationTenant ?? "<none>",
            current ?? "<none>"));
    }

    /// <summary>
    /// Refuses to hand back a context bound to the SHARED database once the scope's tenant turns out
    /// to override this source. That happens when a repository call runs before the tenant is
    /// resolved (the context is created shared) and the tenant is set afterwards: serving it would
    /// read and write the shared database for a tenant that owns its own.
    /// </summary>
    private void GuardSharedContextNotRoutable(DataSourceKey dataSourceKey)
    {
        if (_routedContextTenants.ContainsKey(dataSourceKey) || ResolveTenantOverride(dataSourceKey) is null)
            return;

        throw new InvalidOperationException(string.Format(
            CultureInfo.InvariantCulture,
            "The context for \"{0}\" was created before tenant \"{1}\" was resolved and is bound to the shared database, "
            + "but this tenant overrides the source. Resolve the tenant before the first repository call or use a fresh scope.",
            dataSourceKey,
            tenantContext.TenantId));
    }

    /// <inheritdoc />
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        foreach (var key in GetSourcesInUse())
        {
            // Sources without a configured connection string are skipped (e.g. Cosmos is
            // optional in integration tests that omit its connection string).
            if (string.IsNullOrEmpty(_dataSourceResolver.GetPhysical(key).ConnectionString))
                continue;

            await GetDbContext(key).Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The physical sources this host actually uses: every source backing a registered entity,
    /// plus any already-materialized contexts (e.g. the outbox publish target).
    /// </summary>
    private List<DataSourceKey> GetSourcesInUse() =>
        [.. _entityDataSourceRegistry.GetPhysicalSourcesInUse().Union(_contexts.Sources)];

    /// <inheritdoc />
    /// <remarks>
    /// Iterates all cached contexts and saves each with the current user's ID for audit stamping.
    /// When <see cref="RequestExplicitKeyInsert"/> has been called and a context's engine has an
    /// explicit-key insert dialect (SQL Server: <c>SET IDENTITY_INSERT ON/OFF</c>), scans that
    /// context's change tracker for entities with explicit store-generated key values and splits the
    /// save into one round per table with the toggle switched on.
    /// </remarks>
    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        Saver.SaveChangesAsync(cancellationToken);

    /// <inheritdoc />
    public int SaveChanges() => Saver.SaveChanges();

    /// <inheritdoc />
    public void RequestExplicitKeyInsert() => Saver.RequestExplicitKeyInsert();

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// With multiple physical sources, each gets its own transaction; commits are sequential and
    /// best-effort (no two-phase commit). The outbox is the cross-source consistency mechanism.
    /// </para>
    /// <para>
    /// Re-entrant: a nested call joins the ambient transaction and returns the operation's result
    /// directly. Begin, commit, rollback and the deferred-event flush belong to the outermost call
    /// alone, so the whole nest commits or rolls back as one unit.
    /// </para>
    /// <para>
    /// A returned failed <see cref="Result"/> rolls the transaction back, exactly like an
    /// exception: in a framework that mandates Result-over-exceptions (ADR-013), a handler that
    /// saves and then fails a later invariant must not leave the partial mutation committed.
    /// </para>
    /// <para>
    /// In-process domain event dispatch deferred during the transaction is flushed only after a
    /// successful commit. This also means a retrying execution strategy — which re-runs
    /// <paramref name="operation"/> wholesale on transient failures — cannot dispatch the same
    /// events once per attempt: rollback drops the aborted attempt's deferred work.
    /// </para>
    /// <para>
    /// Internal commands scheduled inside the transaction wake the internal-command processor once,
    /// right after a successful commit, so they run immediately rather than at the next poll. A
    /// rollback, an ambiguous commit or a retry drops the owed wake.
    /// </para>
    /// <para>
    /// Each retry also starts from a clean change tracker. The strategy re-runs the delegate
    /// against the same cached context instances, so entities the failed attempt added are still
    /// Added; without the reset the retry would add them a second time and insert duplicates
    /// (along with a duplicate outbox row per event). Clearing is safe because the delegate
    /// re-executes wholesale and re-reads whatever it needs.
    /// </para>
    /// <para>
    /// A failure of the <b>commit</b> itself is never retried. Its outcome is unknowable (the
    /// database may have applied the transaction and lost only the acknowledgement), and the
    /// strategy would re-run the operation against a possibly-durable commit, duplicating its
    /// writes. Such a failure surfaces as <see cref="TransactionCommitAmbiguousException"/>
    /// instead; the caller owns recovery (verify before any resend: an <c>[Idempotent]</c> request
    /// does NOT replay safely, since its record is stored only for a 2xx; the API answers with the
    /// coded 500 of <c>CommitOutcomeUnknown</c>, and the outbox delivers whatever the commit did make
    /// durable).
    /// </para>
    /// <para>
    /// <b>Limitation, multiple physical sources:</b> commits are sequential, so a commit failure on
    /// source #2 leaves source #1 already committed. The ambiguity is then a partial commit rather
    /// than an unknown one, and the caller's replay is what reconciles it. The thrown
    /// <see cref="TransactionCommitAmbiguousException"/> names each source's outcome (committed,
    /// ambiguous, or rolled back) so that partial state is observable rather than inferred. A
    /// witness row (a marker
    /// written inside each source's transaction that a replay can read to learn what landed) would
    /// close this; it is deliberately not built here: a transaction that touches a single source
    /// needs none.
    /// </para>
    /// </remarks>
    public Task<TResult> ExecuteInTransactionAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default) =>
        Transactions.ExecuteAsync(operation, () => GetDbContext(TransactionStartSource()), cancellationToken);

    /// <inheritdoc />
    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        foreach (var key in GetMigrationTargets())
            await GetDbContext(key).Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The sources this host migrates: every source in use whose resolved
    /// <see cref="PhysicalDataSource.IsMigrationTarget"/> says a migrations pipeline owns its schema
    /// (every SQL Server source, plus a SQLite or PostgreSQL source with a configured migrations
    /// assembly).
    /// <para>
    /// A migration target that resolves no connection string is skipped unless its engine requires
    /// one (SQL Server), which keeps two behaviours intact: an optional SQLite source a test host leaves unconfigured
    /// stays silently absent (exactly as <see cref="EnsureCreatedAsync"/> treats it), while a SQL
    /// Server source with no connection string still fails loudly at startup rather than being
    /// quietly skipped, because for SQL Server that is a misconfiguration, not an option.
    /// </para>
    /// </summary>
    /// <returns>The keys to migrate, in source-in-use order.</returns>
    private List<DataSourceKey> GetMigrationTargets()
    {
        var targets = new List<DataSourceKey>();

        foreach (var key in GetSourcesInUse())
        {
            if (!_dataSourceResolver.GetPhysical(key).IsMigrationTarget)
                continue;

            targets.Add(key);
        }

        return targets;
    }

    /// <inheritdoc />
    public async Task<bool> HasPendingMigrationsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var key in GetMigrationTargets())
        {
            var pending = await GetDbContext(key).Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false);
            if (pending.Any())
                return true;
        }
        return false;
    }

    private void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _contexts.Dispose();
            }
            _disposed = true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            await _contexts.DisposeAsync().ConfigureAwait(false);
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
