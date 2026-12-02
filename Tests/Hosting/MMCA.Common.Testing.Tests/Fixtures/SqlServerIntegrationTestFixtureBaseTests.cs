using System.Text.Json;
using AwesomeAssertions;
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

    private static void WriteSettings(string directory, string fileName, string json) =>
        File.WriteAllText(Path.Combine(directory, fileName), json);

    private void WriteManifest(Dictionary<string, string> manifest) =>
        File.WriteAllText(
            Path.Combine(BaseDirectory, HostDataSourceDiscovery.MvcTestingManifestFileName),
            JsonSerializer.Serialize(manifest));

    private sealed class FakeEntryPoint;
}
