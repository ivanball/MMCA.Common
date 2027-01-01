using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Infrastructure.Persistence.DataSources;

namespace MMCA.Common.Infrastructure.Persistence.Tenancy;

/// <summary>
/// Answers <see cref="IAccountDatabaseTenant"/> from the routing <c>DbContextFactory</c> applies: the
/// tenant owns the accounts when it overrides the data source of every account entity the host maps
/// (<see cref="IAuthUser"/>, <see cref="IEmailIdentifiedUser"/> or <see cref="IErasableUser"/>).
/// </summary>
/// <remarks>
/// The configuration scan runs only for a tenant declared under <c>Tenancy:Tenants</c>, so a host
/// without one pays a dictionary lookup.
/// </remarks>
/// <param name="tenantContext">The scope's tenant.</param>
/// <param name="tenancy">The declared tenants and the data sources they override.</param>
/// <param name="assemblies">Where the host's entity configurations are.</param>
/// <param name="registry">The data source of each entity.</param>
internal sealed class AccountDatabaseTenant(
    ITenantContext tenantContext,
    IOptions<TenancySettings> tenancy,
    IEntityConfigurationAssemblyProvider assemblies,
    IEntityDataSourceRegistry registry) : IAccountDatabaseTenant
{
    /// <inheritdoc />
    public string? TenantId =>
        tenantContext.TenantId is { } tenantId
        && tenancy.Value.Tenants.ContainsKey(tenantId)
        && OwnsTheAccounts(tenantId)
            ? tenantId
            : null;

    private static bool IsAccount(Type entityType) =>
        entityType.IsAssignableTo(typeof(IAuthUser))
        || entityType.IsAssignableTo(typeof(IEmailIdentifiedUser))
        || entityType.IsAssignableTo(typeof(IErasableUser));

    private bool OwnsTheAccounts(string tenantId)
    {
        var found = false;
        foreach (var (_, entityType) in EntityDataSourceRegistry.EnumerateEntityConfigurations(
            assemblies.GetConfigurationAssemblies()))
        {
            if (!IsAccount(entityType) || !registry.TryGetDataSourceKey(entityType.FullName!, out var source))
            {
                continue;
            }

            if (tenancy.Value.OverrideFor(tenantId, source) is null)
            {
                return false;
            }

            found = true;
        }

        return found;
    }
}
