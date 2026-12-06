namespace MMCA.Common.Domain.Interfaces;

/// <summary>
/// Opt-in marker: an entity carrying this interface belongs to exactly one tenant, and every read
/// and write the framework performs on it is scoped to the tenant resolved for the current request.
/// </summary>
/// <remarks>
/// <para>
/// <b>Reads.</b> A named <c>Tenant</c> global query filter is applied to every non-owned entity
/// carrying this interface, alongside the existing <c>SoftDelete</c> filter; named filters compose
/// with AND, so a tenant never sees another tenant's rows and never sees soft-deleted ones. When no
/// tenant is resolved the filter fails closed and the query sees no tenant-owned rows; a system
/// operation (a processor, a seeder, a retention sweep) that must see every tenant declares an
/// all-tenants scope with <c>ITenantContext.SetAllTenants()</c>.
/// </para>
/// <para>
/// <b>Writes.</b> <c>TenantSaveChangesInterceptor</c> stamps <see cref="TenantId"/> on insert and
/// refuses a save that would write across the tenant boundary; a scope with no resolved tenant
/// writes a tenanted row only when it is an all-tenants scope. The property is therefore read-only
/// on the domain type: the value is not a caller's to choose, and EF writes it through the backing
/// field.
/// </para>
/// <para>
/// <b>The identifier is a <see langword="string"/>, capped at 64 characters.</b> It arrives from a
/// claim, a header, or configuration, all of which are strings, so a stronger domain type would
/// only add a conversion at every boundary without adding a guarantee.
/// </para>
/// <para>
/// <b>Marking is not host-gated.</b> The filter and the interceptor are always present; they are
/// inert only for entities that do not carry this interface. A marked entity in a scope that
/// resolved no tenant fails closed: unless the scope was declared all-tenants it reads no rows and
/// may not write a row that names a tenant, and an untenanted insert is refused in either scope.
/// Adopting tenancy is the combination of marking entities,
/// calling <c>AddMultiTenancy(configuration)</c>, and setting <c>Tenancy:Enabled</c>.
/// </para>
/// </remarks>
public interface ITenantEntity
{
    /// <summary>
    /// Gets the identifier of the tenant that owns this entity. Assigned by the framework on
    /// insert; never set by application code.
    /// </summary>
    string TenantId { get; }
}
