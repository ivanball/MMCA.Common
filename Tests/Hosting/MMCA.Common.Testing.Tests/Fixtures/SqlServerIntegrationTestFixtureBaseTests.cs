using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.SqlClient;
using MMCA.Common.Testing.Fixtures;
using Xunit;

namespace MMCA.Common.Testing.Tests.Fixtures;

/// <summary>
/// Covers the host-free half of <see cref="SqlServerIntegrationTestFixtureBase{TEntryPoint}"/>: finding
/// the content root the host will load its settings from and re-pointing the named SQL Server
/// <c>DataSources</c> entries it declares. Booting a host needs SQL Server, which only the consumers'
/// CI integration tiers have.
/// </summary>
public sealed class SqlServerIntegrationTestFixtureBaseTests : IDisposable
{
    private const string TestDatabase = "Server=test;Database=Throwaway_1";

    // Item 6: the host-free entry point of the database-per-source mode (assumed name, see the test).
    private const string PerSourceEntryPointName = "PushDataSourceDatabaseOverrides";

    private static readonly string[] PerSourceNames = ["Conference", "Engagement"];

    private static readonly string[] PerSourceVariables =
    [
        "DataSources__Conference__SQLServerConnectionString",
        "DataSources__Engagement__SQLServerConnectionString",
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mmca-sqlfixture-{Guid.NewGuid():N}");

    public SqlServerIntegrationTestFixtureBaseTests()
    {
        Directory.CreateDirectory(BaseDirectory);
        Directory.CreateDirectory(ProjectDirectory);
    }

    private string BaseDirectory => Path.Combine(_root, "bin");

    private string ProjectDirectory => Path.Combine(_root, "project");

    private static string EntryPointFullName => typeof(FakeEntryPoint).Assembly.FullName!;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ResolveContentRoot_UsesTheProjectDirectoryTheMvcTestingManifestNames()
    {
        WriteManifest(new() { [EntryPointFullName] = ProjectDirectory });

        HostDataSourceDiscovery.ResolveContentRoot(EntryPointFullName, BaseDirectory)
            .Should().Be(ProjectDirectory);
    }

    [Fact]
    public void ResolveContentRoot_MapsThePublishedTildeToTheBaseDirectory()
    {
        WriteManifest(new() { [EntryPointFullName] = "~" });

        HostDataSourceDiscovery.ResolveContentRoot(EntryPointFullName, BaseDirectory)
            .Should().Be(BaseDirectory);
    }

    [Fact]
    public void ResolveContentRoot_FallsBackToTheBaseDirectory_WithoutAManifest() =>
        HostDataSourceDiscovery.ResolveContentRoot(EntryPointFullName, BaseDirectory)
            .Should().Be(BaseDirectory);

    [Fact]
    public void ResolveContentRoot_FallsBackToTheBaseDirectory_WhenTheManifestOmitsTheHost()
    {
        WriteManifest(new() { ["Some.Other.Host, Version=1.0.0.0"] = ProjectDirectory });

        HostDataSourceDiscovery.ResolveContentRoot(EntryPointFullName, BaseDirectory)
            .Should().Be(BaseDirectory);
    }

    [Fact]
    public void ReadSqlServerDataSourceNames_ListsOnlyTheEntriesWithASqlServerConnection()
    {
        WriteSettings(ProjectDirectory, "appsettings.json", """
            { "DataSources": {
            """ + """
            "Identity": { "SQLServerConnectionString": "Server=localhost;Database=App_Identity", "SQLServerMigrationsAssembly": "App.Migrations.SqlServer.Identity" },
            """ + """
            "Reporting": { "PostgreSQLConnectionString": "Host=localhost;Database=reporting" } } }
            """);
        WriteSettings(ProjectDirectory, "appsettings.Testing.json", """
            { "DataSources": { "Audit": { "SQLServerConnectionString": "Server=localhost;Database=App_Audit" } } }
            """);

        HostDataSourceDiscovery.ReadSqlServerDataSourceNames(ProjectDirectory, "Testing")
            .Should().BeEquivalentTo("Identity", "Audit");
    }

    [Fact]
    public void ReadSqlServerDataSourceNames_IgnoresTheDevelopmentFile()
    {
        WriteSettings(ProjectDirectory, "appsettings.Development.json", """
            { "DataSources": { "Identity": { "SQLServerConnectionString": "Server=localhost;Database=App_Identity" } } }
            """);

        HostDataSourceDiscovery.ReadSqlServerDataSourceNames(ProjectDirectory, "Testing").Should().BeEmpty();
    }

    [Fact]
    public void ReadSqlServerDataSourceNames_IsEmpty_ForAHostWithoutSettingsFiles() =>
        HostDataSourceDiscovery.ReadSqlServerDataSourceNames(ProjectDirectory, "Testing").Should().BeEmpty();

    [Fact]
    public void PushDataSourceOverrides_RepointsEveryDeclaredSqlServerEntryAtTheTestDatabase()
    {
        WriteManifest(new() { [EntryPointFullName] = ProjectDirectory });
        WriteSettings(ProjectDirectory, "appsettings.json", """
            { "ConnectionStrings": { "SQLServerConnectionString": "Server=localhost;Database=App" }, "DataSources": {
            """ + """
            "Conference": { "SQLServerConnectionString": "Server=localhost;Database=App_Conference" },
            """ + """
            "Engagement": { "SQLServerConnectionString": "Server=localhost;Database=App_Engagement" } } }
            """);
        var pushed = new Dictionary<string, string?>(StringComparer.Ordinal);

        SqlServerIntegrationTestFixtureBase<FakeEntryPoint>.PushDataSourceOverrides(
            (key, value) => pushed[key] = value, TestDatabase, BaseDirectory);

        pushed.Should().BeEquivalentTo(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DataSources__Conference__SQLServerConnectionString"] = TestDatabase,
            ["DataSources__Engagement__SQLServerConnectionString"] = TestDatabase,
        });
    }

    [Fact]
    public void PushDataSourceOverrides_PushesNothing_ForAHostWithoutADataSourcesSection()
    {
        WriteSettings(BaseDirectory, "appsettings.json", """
            { "ConnectionStrings": { "SQLServerConnectionString": "Server=localhost;Database=App" } }
            """);
        var pushed = new Dictionary<string, string?>(StringComparer.Ordinal);

        SqlServerIntegrationTestFixtureBase<FakeEntryPoint>.PushDataSourceOverrides(
            (key, value) => pushed[key] = value, TestDatabase, BaseDirectory);

        pushed.Should().BeEmpty();
    }

    // Item 6 (database per data source, opt-in). The host-free half of the new mode: every declared SQL
    // Server entry gets a database of its own on the same server, and the per-source strings come back
    // keyed by source name so the fixture can expose them beside ConnectionString. The entry point does
    // not exist yet, so it is reached by name; the default mode is pinned by the two tests above.
    [Fact]
    public void PushDataSourceDatabaseOverrides_GivesEveryDeclaredSqlServerEntryItsOwnThrowawayDatabase()
    {
        const string serverBase = "Server=ci-sql,1433;User Id=sa;Password=secret;TrustServerCertificate=True";
        const string databaseName = "App_IntegrationTest_0123456789abcdef";
        WriteManifest(new() { [EntryPointFullName] = ProjectDirectory });
        WriteSettings(ProjectDirectory, "appsettings.json", """
            { "ConnectionStrings": { "SQLServerConnectionString": "Server=localhost;Database=App" }, "DataSources": {
            """ + """
            "Conference": { "SQLServerConnectionString": "Server=localhost;Database=App_Conference" },
            """ + """
            "Engagement": { "SQLServerConnectionString": "Server=localhost;Database=App_Engagement" },
            """ + """
            "Reporting": { "PostgreSQLConnectionString": "Host=localhost;Database=reporting" } } }
            """);
        var pushed = new Dictionary<string, string?>(StringComparer.Ordinal);
        var topLevel = CrossServiceFixtureBase.ComposeConnectionString(serverBase, databaseName);

        var entryPoint = typeof(SqlServerIntegrationTestFixtureBase<FakeEntryPoint>).GetMethod(
            PerSourceEntryPointName,
            BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(Action<string, string?>), typeof(string), typeof(string), typeof(string)]);
        entryPoint.Should().NotBeNull(
            "item 6 adds an opt-in mode in which each declared DataSources entry gets its own throwaway database, " +
            "reached without a host through internal static {0}(setEnvironmentVariable, serverBase, databaseName, baseDirectory)",
            PerSourceEntryPointName);

        var exposed = entryPoint!.Invoke(
            null,
            [(Action<string, string?>)((key, value) => pushed[key] = value), serverBase, databaseName, BaseDirectory])
            .Should().BeAssignableTo<IReadOnlyDictionary<string, string>>().Subject;

        pushed.Keys.Should().BeEquivalentTo(
            PerSourceVariables,
            "only the SQL Server entries the host declares get a database; the PostgreSQL entry is left alone");
        exposed.Keys.Should().BeEquivalentTo(PerSourceNames, "the test reads each database by source name");
        exposed["Conference"].Should().Be(pushed["DataSources__Conference__SQLServerConnectionString"]);
        exposed["Engagement"].Should().Be(pushed["DataSources__Engagement__SQLServerConnectionString"]);

        var catalogs = exposed.Values.Select(static value => new SqlConnectionStringBuilder(value).InitialCatalog).ToList();
        catalogs.Should().OnlyHaveUniqueItems("each source is migrated, reset and dropped on its own database");
        catalogs.Should().NotContain(databaseName, "the top-level string keeps the fixture's own database");
        catalogs.Should().AllSatisfy(catalog => catalog.Should().StartWith(
            databaseName,
            "a per-source database carries the fixture's unique throwaway name, so two runs on one server never share it"));
        exposed.Values.Should().NotContain(topLevel);
        exposed.Values.Should().AllSatisfy(value =>
            new SqlConnectionStringBuilder(value).DataSource.Should().Be("ci-sql,1433", "every database lives on the configured server"));
    }

    // A tenant of the host may name connections of its own, and such an entry wins over the source's. Left
    // alone, that tenant's calls would leave the throwaway database for the developer's local one.
    [Fact]
    public void PushTenantDataSourceOverrides_RepointsEverySqlServerEntryOfEveryTenantAtTheTestDatabase()
    {
        WriteTenantSettings();

        PushTenantOverrides(ReadOnlyDictionary<string, string>.Empty).Should().BeEquivalentTo(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Tenancy__Tenants__acme__DataSources__Default__SQLServerConnectionString"] = TestDatabase,
                ["Tenancy__Tenants__acme__DataSources__Conference__SQLServerConnectionString"] = TestDatabase,
                ["Tenancy__Tenants__globex__DataSources__Default__SQLServerConnectionString"] = TestDatabase,
            },
            "a PostgreSQL entry and a tenant without connections of its own get no SQL Server one");
    }

    // Per source: a tenant's Conference rows belong in the Conference database, which is the one that has
    // the tables. The Default source has none of its own here, so it stays on the fixture's database.
    [Fact]
    public void PushTenantDataSourceOverrides_FollowsTheSourcesOwnDatabase_InThePerSourceMode()
    {
        WriteTenantSettings();
        var perSource = SqlServerIntegrationTestFixtureBase<FakeEntryPoint>.PushDataSourceDatabaseOverrides(
            static (_, _) => { }, "Server=test", "Throwaway_1", BaseDirectory);

        var pushed = PushTenantOverrides(perSource);

        new SqlConnectionStringBuilder(pushed["Tenancy__Tenants__acme__DataSources__Conference__SQLServerConnectionString"])
            .InitialCatalog.Should().Be("Throwaway_1_Conference");
        pushed["Tenancy__Tenants__acme__DataSources__Default__SQLServerConnectionString"].Should().Be(TestDatabase);
        pushed["Tenancy__Tenants__globex__DataSources__Default__SQLServerConnectionString"].Should().Be(TestDatabase);
        pushed.Should().HaveCount(3);
    }

    [Fact]
    public void PushTenantDataSourceOverrides_PushesNothing_ForAHostWithoutTenants()
    {
        WriteSettings(BaseDirectory, "appsettings.json",
            """ { "DataSources": { "Conference": { "SQLServerConnectionString": "Server=localhost;Database=App_Conference" } }, """ +
            """ "Tenancy": { "Enabled": false } } """);

        PushTenantOverrides(ReadOnlyDictionary<string, string>.Empty).Should().BeEmpty();
    }

    // The host runs in the Testing environment, so a tenant that only appsettings.Testing.json gives a
    // connection counts, and one that only the Development file does is never read by the host.
    [Fact]
    public void PushTenantDataSourceOverrides_ReadsTheFileOfTheTestEnvironment_AndNoOther()
    {
        WriteSettings(BaseDirectory, "appsettings.json", """{ "Tenancy": { "Tenants": { "acme": { } } } }""");
        WriteSettings(BaseDirectory, "appsettings.Testing.json", TenantWithADefaultConnection("acme"));
        WriteSettings(BaseDirectory, "appsettings.Development.json", TenantWithADefaultConnection("globex"));

        PushTenantOverrides(ReadOnlyDictionary<string, string>.Empty).Keys
            .Should().Equal("Tenancy__Tenants__acme__DataSources__Default__SQLServerConnectionString");
    }

    private static void WriteSettings(string directory, string fileName, string json) =>
        File.WriteAllText(Path.Combine(directory, fileName), json);

    private void WriteManifest(Dictionary<string, string> manifest) =>
        File.WriteAllText(
            Path.Combine(BaseDirectory, HostDataSourceDiscovery.MvcTestingManifestFileName),
            JsonSerializer.Serialize(manifest));

    private static string TenantWithADefaultConnection(string tenant) =>
        $$"""{ "Tenancy": { "Tenants": { "{{tenant}}": { "DataSources": """ +
        """ { "Default": { "SQLServerConnectionString": "Server=localhost;Database=App" } } } } } } """;

    private void WriteTenantSettings()
    {
        WriteManifest(new() { [EntryPointFullName] = ProjectDirectory });
        WriteSettings(ProjectDirectory, "appsettings.json",
            """ { "DataSources": { "Conference": { "SQLServerConnectionString": "Server=localhost;Database=App_Conference" } }, """ +
            """ "Tenancy": { "Tenants": { """ +
            """ "acme": { "DataSources": { """ +
            """ "Default": { "SQLServerConnectionString": "Server=localhost;Database=Acme" }, """ +
            """ "Conference": { "SQLServerConnectionString": "Server=localhost;Database=Acme_Conference" }, """ +
            """ "Reporting": { "PostgreSQLConnectionString": "Host=localhost;Database=acme_reporting" } } }, """ +
            """ "globex": { "DataSources": { """ +
            """ "Default": { "SQLServerConnectionString": "Server=localhost;Database=Globex" } } }, """ +
            """ "initech": { } } } } """);
    }

    private Dictionary<string, string?> PushTenantOverrides(IReadOnlyDictionary<string, string> perSource)
    {
        var pushed = new Dictionary<string, string?>(StringComparer.Ordinal);
        SqlServerIntegrationTestFixtureBase<FakeEntryPoint>.PushTenantDataSourceOverrides(
            (key, value) => pushed[key] = value, TestDatabase, perSource, BaseDirectory);
        return pushed;
    }

    private sealed class FakeEntryPoint;
}
