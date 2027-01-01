using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

namespace MMCA.Common.Infrastructure.Persistence.Tenancy;

/// <summary>
/// The one rule for which database a tenant's data source is in, shared by the context routing and by
/// <see cref="AccountDatabaseTenant"/>, so the two cannot disagree.
/// </summary>
internal static class TenantDataSourceRouting
{
    /// <summary>
    /// The tenant's own connection for the source, or <see langword="null"/> when the source stays
    /// shared: the tenant declares no override for it, or overrides it on a different engine only.
    /// </summary>
    /// <param name="settings">The tenancy settings.</param>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="source">The physical data source.</param>
    /// <returns>The override and its connection string for the source's engine.</returns>
    internal static (TenantDataSourceOverrideSettings Settings, string ConnectionString)? OverrideFor(
        this TenancySettings settings,
        string tenantId,
        DataSourceKey source) =>
        settings.Tenants.TryGetValue(tenantId, out var tenant)
        && tenant.DataSources.TryGetValue(source.Name, out var over)
        && TenancySettingsValidator.ConnectionStringFor(source.Engine, over) is { } connectionString
        && !string.IsNullOrWhiteSpace(connectionString)
            ? (over, connectionString)
            : null;
}
