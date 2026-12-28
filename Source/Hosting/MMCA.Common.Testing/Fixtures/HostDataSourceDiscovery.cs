using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace MMCA.Common.Testing.Fixtures;

/// <summary>
/// Finds the named SQL Server <c>DataSources</c> entries a service host declares, its tenants' own ones
/// included, BEFORE the host is built, so <see cref="SqlServerIntegrationTestFixtureBase{TEntryPoint}"/> can re-point each of them
/// at the throwaway test database. The host reads its data-source configuration at configure-time, so
/// the names have to come from the same settings files the host will load rather than from the host.
/// </summary>
internal static class HostDataSourceDiscovery
{
    /// <summary>The manifest <c>Microsoft.AspNetCore.Mvc.Testing</c> writes next to the test assembly.</summary>
    internal const string MvcTestingManifestFileName = "MvcTestingAppManifest.json";

    /// <summary>
    /// The content root <c>WebApplicationFactory</c> uses for <paramref name="entryPointAssemblyFullName"/>:
    /// the project directory the Mvc.Testing manifest in <paramref name="baseDirectory"/> maps it to
    /// (<c>~</c> meaning the base directory itself, as a published test layout writes it), otherwise
    /// <paramref name="baseDirectory"/>, where the referenced host's settings files are copied.
    /// </summary>
    internal static string ResolveContentRoot(string entryPointAssemblyFullName, string baseDirectory)
    {
        var manifestPath = Path.Combine(baseDirectory, MvcTestingManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return baseDirectory;
        }

        var manifest = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(manifestPath));
        if (manifest is null || !manifest.TryGetValue(entryPointAssemblyFullName, out var contentRoot))
        {
            return baseDirectory;
        }

        return string.Equals(contentRoot, "~", StringComparison.Ordinal) ? baseDirectory : contentRoot;
    }

    /// <summary>
    /// The names of the <c>DataSources</c> entries that declare a <c>SQLServerConnectionString</c> in
    /// <c>appsettings.json</c> or <c>appsettings.{environmentName}.json</c> under
    /// <paramref name="contentRoot"/>. Entries for another engine are left out: overriding them would
    /// add a SQL Server source the host never declared.
    /// </summary>
    internal static IReadOnlyList<string> ReadSqlServerDataSourceNames(string contentRoot, string environmentName) =>
        ReadSettings(contentRoot, environmentName, static settings => SqlServerEntryNames(settings.GetSection("DataSources")));

    /// <summary>
    /// The (tenant, source) pairs of the <c>Tenancy:Tenants:{tenant}:DataSources:{source}</c> entries that
    /// declare a <c>SQLServerConnectionString</c> in the same settings files. Entries for another engine
    /// are left out, as above.
    /// </summary>
    internal static IReadOnlyList<(string Tenant, string Source)> ReadSqlServerTenantDataSources(string contentRoot, string environmentName) =>
        ReadSettings<(string Tenant, string Source)>(contentRoot, environmentName, static settings =>
            settings.GetSection("Tenancy:Tenants").GetChildren()
                .SelectMany(static tenant => SqlServerEntryNames(tenant.GetSection("DataSources"))
                    .Select(source => (tenant.Key, source))));

    private static IEnumerable<string> SqlServerEntryNames(IConfigurationSection dataSources) =>
        dataSources.GetChildren()
            .Where(static entry => !string.IsNullOrWhiteSpace(entry["SQLServerConnectionString"]))
            .Select(static entry => entry.Key);

    private static IReadOnlyList<T> ReadSettings<T>(
        string contentRoot,
        string environmentName,
        Func<IConfigurationRoot, IEnumerable<T>> read)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(contentRoot)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile($"appsettings.{environmentName}.json", optional: true, reloadOnChange: false)
            .Build();

        try
        {
            return [.. read(configuration)];
        }
        finally
        {
            // SetBasePath roots a PhysicalFileProvider the configuration root owns.
            (configuration as IDisposable)?.Dispose();
        }
    }
}
