using System.Globalization;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Context;

/// <summary>
/// Scoped service holding the tenant the current request runs as. Unresolved until
/// <see cref="SetTenant"/> is called; an unresolved scope reads no tenant-owned rows, and a system
/// operation that must see every tenant declares so with <see cref="SetAllTenants"/>. A scope
/// created while a background hop (an outbox row, a broker message, an internal command) is being
/// delivered starts with the tenant that hop restored, and a scope created while an event is handled
/// in the process that raised it starts with the tenant of the scope that saved, so a handler that
/// opens its own scope runs under the original tenant.
/// </summary>
/// <remarks>
/// Work for another tenant, or for all of them, inside a handler needs a scope that starts without
/// that tenant: open it with <c>TenantDataSourceTargets.CreateTenantScope</c>. On a plain scope
/// <see cref="SetAllTenants"/> and a different <see cref="SetTenant"/> throw there.
/// </remarks>
public sealed class TenantContext : ITenantContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TenantContext"/> class, seeded with the tenant
    /// of the enclosing background hop or in-process event dispatch when there is one.
    /// </summary>
    public TenantContext() => TenantId = AmbientOrigin.Current?.TenantId;

    /// <inheritdoc />
    public string? TenantId { get; private set; }

    /// <inheritdoc />
    public bool IsResolved => TenantId is not null;

    /// <inheritdoc />
    public bool IsAllTenants { get; private set; }

    /// <inheritdoc />
    public void SetAllTenants()
    {
        if (TenantId is not null)
        {
            throw new InvalidOperationException(string.Format(
                CultureInfo.InvariantCulture,
                "The tenant for this scope is already \"{0}\" and cannot be widened to every tenant. "
                + "Start a new scope for a system operation that must see every tenant.",
                TenantId));
        }

        IsAllTenants = true;
    }

    /// <inheritdoc />
    public void SetTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        if (IsAllTenants)
        {
            throw new InvalidOperationException(string.Format(
                CultureInfo.InvariantCulture,
                "This scope was declared an all-tenants scope and cannot be narrowed to \"{0}\". "
                + "Anything already read in this scope saw every tenant; start a new scope for one tenant.",
                tenantId));
        }

        if (TenantId is null)
        {
            TenantId = tenantId;
            return;
        }

        // Idempotent for the same value: the middleware and a background worker that re-asserts the
        // tenant on the same scope must not fight each other.
        if (string.Equals(TenantId, tenantId, StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException(string.Format(
            CultureInfo.InvariantCulture,
            "The tenant for this scope is already \"{0}\" and cannot be changed to \"{1}\". "
            + "Anything already read or tracked in this scope was scoped to the first tenant; "
            + "start a new scope for a different tenant.",
            TenantId,
            tenantId));
    }
}
