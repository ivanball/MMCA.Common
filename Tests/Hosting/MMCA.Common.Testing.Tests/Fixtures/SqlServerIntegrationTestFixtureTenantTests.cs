using System.Collections.ObjectModel;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using MMCA.Common.Testing.Fixtures;
using Xunit;

namespace MMCA.Common.Testing.Tests.Fixtures;

/// <summary>
/// What a host with tenants reads for them once the fixture has run up to the host build: the settings
/// files under the process environment, as a web host layers them. The probe throws where the host would be
/// built, so no host boots and no database is opened. The tests write process-wide environment variables and
/// a settings file into the test output folder, so they run in the collection that never runs beside another class.
/// </summary>
[Collection(FixtureProcessEnvironmentCollection.Name)]
public sealed class SqlServerIntegrationTestFixtureTenantTests
{
    private const string AcmeDefault = "Tenancy:Tenants:acme:DataSources:Default:SQLServerConnectionString";
    private const string AcmeConference = "Tenancy:Tenants:acme:DataSources:Conference:SQLServerConnectionString";

    [Fact]
    public async Task TheHost_ReadsTheFixturesDatabase_ForEveryConnectionOfATenant()
    {
        var fixture = new TenantProbe();

        var host = await SettingsAtHostBuildAsync(fixture);

        host[AcmeDefault].Should().Be(fixture.ConnectionString);
        host[AcmeConference].Should().Be(fixture.ConnectionString);
    }

    [Fact]
    public async Task TheHost_ReadsTheSourcesOwnDatabase_ForATenant_InThePerSourceMode()
    {
        var fixture = new TenantProbe { PerSource = true };

        var host = await SettingsAtHostBuildAsync(fixture);

        host[AcmeDefault].Should().Be(fixture.ConnectionString);
        host[AcmeConference].Should().Be(fixture.DataSourceConnectionStrings["Conference"]);
        new SqlConnectionStringBuilder(host[AcmeConference]).InitialCatalog.Should().EndWith("_Conference");
    }

    // How a fixture gives one tenant a database of its own.
    [Fact]
    public async Task AValueTheFixtureSetsForATenant_WinsOverTheBases()
    {
        const string own = "Server=test;Database=Acme_Only";
        var fixture = new TenantProbe { OwnSettings = new Dictionary<string, string?>(StringComparer.Ordinal) { [AcmeDefault] = own } };

        var host = await SettingsAtHostBuildAsync(fixture);

        host[AcmeDefault].Should().Be(own);
        host[AcmeConference].Should().Be(fixture.ConnectionString, "what the fixture does not set keeps the base's value");
    }

    [Fact]
    public async Task TheTenantsConnections_AreGoneFromTheEnvironment_OnceTheFixtureHasEnded()
    {
        await SettingsAtHostBuildAsync(new TenantProbe());

        Environment.GetEnvironmentVariable(TenantProbe.EnvironmentKey(AcmeDefault)).Should().BeNull();
        Environment.GetEnvironmentVariable(TenantProbe.EnvironmentKey(AcmeConference)).Should().BeNull();
    }

    // Runs the fixture over a host that declares one tenant with two connections of its own.
    private static async Task<IConfiguration> SettingsAtHostBuildAsync(TenantProbe fixture)
    {
        // CreateNew: never overwrite a settings file this test did not write.
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.Testing.json");
        await using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)))
        {
            await writer.WriteAsync(
                """ { "DataSources": { "Conference": { "SQLServerConnectionString": "Server=localhost;Database=Probe_Conference" } }, """ +
                """ "Tenancy": { "Tenants": { "acme": { "DataSources": { """ +
                """ "Default": { "SQLServerConnectionString": "Server=localhost;Database=Acme" }, """ +
                """ "Conference": { "SQLServerConnectionString": "Server=localhost;Database=Acme_Conference" } } } } } } """);
        }

        try
        {
            var act = () => fixture.InitializeAsync().AsTask();
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(TenantProbe.NoHostMessage);
        }
        finally
        {
            await fixture.DisposeAsync();
            File.Delete(path);
        }

        return fixture.HostSettings!;
    }

    private sealed class TenantProbe : SqlServerIntegrationTestFixtureBase<ProbeEntryPoint>
    {
        public const string NoHostMessage = "probe: no host is built in this test";

        public bool PerSource { get; init; }

        public IReadOnlyDictionary<string, string?> OwnSettings { get; init; } = ReadOnlyDictionary<string, string?>.Empty;

        public IConfiguration? HostSettings { get; private set; }

        // Never set, so the base falls back to its LocalDB default; nothing here opens a connection.
        protected override string SqlBaseEnvironmentVariable => "MMCA_TEST_PROBE_FIXTURE_SQL_BASE_UNSET";

        protected override string DatabaseNamePrefix => "TenantProbe";

        protected override bool UseDatabasePerDataSource => PerSource;

        public static string EnvironmentKey(string setting) => setting.Replace(":", "__", StringComparison.Ordinal);

        protected override void ConfigureTestEnvironment(Action<string, string?> setEnvironmentVariable)
        {
            foreach (var (setting, value) in OwnSettings)
            {
                setEnvironmentVariable(EnvironmentKey(setting), value);
            }
        }

        // Read here, where a web host reads them, and kept in memory: the environment is put back afterwards.
        protected override WebApplicationFactory<ProbeEntryPoint> CreateFactory()
        {
            HostSettings = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.Testing.json")
                .AddEnvironmentVariables()
                .Build();
            throw new InvalidOperationException(NoHostMessage);
        }
    }

    private sealed class ProbeEntryPoint;
}
