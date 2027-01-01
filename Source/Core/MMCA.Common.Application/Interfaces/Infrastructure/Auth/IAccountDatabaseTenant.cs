namespace MMCA.Common.Application.Interfaces.Infrastructure.Auth;

/// <summary>
/// Whether the accounts this scope works with live in a database of the scope's own tenant. User ids
/// start again in each such database, so a record another service reads by user id must name the tenant
/// too. Accounts in the shared database have ids no tenant repeats, and one account may be used in
/// several tenants, so a record about them must not name one.
/// </summary>
public interface IAccountDatabaseTenant
{
    /// <summary>
    /// The tenant whose own database holds the accounts, or <see langword="null"/> when the accounts are
    /// in the shared database, when no tenant is resolved, or when the host maps no account entity.
    /// </summary>
    string? TenantId { get; }
}
