namespace MMCA.Common.Application.Interfaces;

/// <summary>
/// Provides access to the tenant the current scope runs as. Set by
/// <c>TenantResolutionMiddleware</c> from a claim or a trusted header, and read by the persistence
/// layer (query filters, the tenant save interceptor, per-tenant database routing) and by the
/// caching decorators.
/// </summary>
/// <remarks>
/// <para>
/// Mirrors <see cref="ICorrelationContext"/>: one scoped instance per request, populated once at
/// the edge. Unlike the correlation id there is no generated fallback, and an unresolved tenant
/// fails closed: it reads no tenant-owned rows at all. A system operation that must see every
/// tenant (a processor, a seeder, a retention sweep, an operator flow) says so explicitly with
/// <see cref="SetAllTenants"/>, so "see everything" is always a decision in code and never the
/// accident of a request that carried no tenant.
/// </para>
/// <para>
/// <b>One scope, one answer.</b> <see cref="SetTenant"/> and <see cref="SetAllTenants"/> each accept
/// the state already held and throw on any other. A scope whose tenant changed mid-flight would
/// have already read rows under the previous answer, and there is no honest way to reconcile that
/// after the fact.
/// </para>
/// </remarks>
public interface ITenantContext
{
    /// <summary>
    /// Gets the tenant identifier for the current scope, or <see langword="null"/> when no tenant
    /// has been resolved (including an all-tenants scope, which names no single tenant).
    /// </summary>
    string? TenantId { get; }

    /// <summary>Gets a value indicating whether a single tenant has been resolved for this scope.</summary>
    bool IsResolved { get; }

    /// <summary>
    /// Gets a value indicating whether this scope was declared a system scope that sees every
    /// tenant's rows (<see cref="SetAllTenants"/>).
    /// </summary>
    bool IsAllTenants { get; }

    /// <summary>
    /// Sets the tenant for the current scope. Idempotent for the value already held.
    /// </summary>
    /// <param name="tenantId">The tenant identifier to set.</param>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty, or whitespace.</exception>
    /// <exception cref="InvalidOperationException">
    /// A different tenant was already resolved for this scope, or the scope is an all-tenants scope.
    /// </exception>
    void SetTenant(string tenantId);

    /// <summary>
    /// Declares the current scope a system scope that reads and writes every tenant's rows.
    /// Idempotent. Inserts still need an explicit tenant on each row; the tenant save interceptor
    /// refuses an untenanted one. A scope that resolved no tenant WITHOUT this declaration may not
    /// write a tenanted row at all.
    /// </summary>
    /// <exception cref="InvalidOperationException">A tenant was already resolved for this scope.</exception>
    void SetAllTenants();
}
