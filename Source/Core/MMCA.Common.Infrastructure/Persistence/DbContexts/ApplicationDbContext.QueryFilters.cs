using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

public abstract partial class ApplicationDbContext
{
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
}
