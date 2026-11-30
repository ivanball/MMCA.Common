using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Design;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.ModelSnapshots;

/// <summary>
/// Golden EF models of the framework's own tables, per relational engine, as <c>dotnet ef</c> would
/// see them: the design-time model each engine context builds through
/// <see cref="DesignTimeDbContextHelper"/>'s wiring, serialized with every annotation. Three
/// configurations per engine: no optional table enabled, every optional table enabled on the
/// <c>Default</c> source, and every optional table enabled on a named source (where the host-scoped
/// job table must stay out). A change to any column, index, filter, key or annotation of a framework
/// table, or to which tables a configuration maps, shows up as a reviewable diff of a golden file, so
/// a refactor of how the base context assembles its model (ADR-148, model contributors) is proved
/// byte-identical rather than argued.
/// Regenerate deliberately with <c>MMCA_UPDATE_MODEL_SNAPSHOTS=1</c>, then review the diff.
/// </summary>
/// <remarks>
/// Each context is built with EF's service-provider caching OFF. EF's model cache is process-wide and
/// keyed by <see cref="DataSourceModelCacheKeyFactory"/>, which does not cover the configuration
/// assemblies; with caching on, another test's <c>Default</c>-source model could stand in for the one
/// under test and make this suite order-dependent. The cache key itself is
/// <c>ModelCacheKeyGateTests</c>'s subject.
/// </remarks>
public sealed class FrameworkModelSnapshotTests
{
    private const string UpdateVariable = "MMCA_UPDATE_MODEL_SNAPSHOTS";
    private const string NamedSource = "ModelSnapshotNamed";

    /// <summary>Which optional tables a case enables, and on which source.</summary>
    public enum Configuration
    {
        /// <summary>No optional table: the model a host that opts into nothing has.</summary>
        None,

        /// <summary>Every optional table, on the <c>Default</c> source.</summary>
        AllOnDefault,

        /// <summary>Every optional table, on a named source (the job table is Default-only).</summary>
        AllOnNamed,
    }

    /// <summary>Gets every engine and configuration, one theory row each.</summary>
    public static TheoryData<DataSource, Configuration> Cases
    {
        get
        {
            var cases = new TheoryData<DataSource, Configuration>();
            foreach (var engine in new[] { DataSource.SQLServer, DataSource.PostgreSQL, DataSource.Sqlite })
            {
                foreach (var configuration in Enum.GetValues<Configuration>())
                {
                    cases.Add(engine, configuration);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void FrameworkModel_MatchesTheGoldenSnapshot(DataSource engine, Configuration configuration)
    {
        using var context = CreateContext(engine, configuration);

        AssertGolden(Serialize(context), $"{engine}.{configuration}");
    }

    [Fact]
    public void AllOnDefault_MapsEveryOptionalTable()
    {
        // A guard on the goldens themselves: a snapshot generated while a flag silently failed to open
        // its table would pin the wrong model forever.
        using var context = CreateContext(DataSource.SQLServer, Configuration.AllOnDefault);

        var tables = context.GetService<IDesignTimeModel>().Model.GetEntityTypes()
            .Select(entity => entity.GetTableName())
            .ToList();

        tables.Should().Contain(
            [
                "ScheduledJobs", "AuditTrailEntries", "RefreshSessions", "PermissionGrants", "ViewAsGrants",
                "FeatureFlagOverrides", "PasskeyCredentials", "MachineClients", "WebhookSubscriptions",
            ]);
    }

    [Fact]
    public void AllOnNamed_LeavesTheHostScopedJobTableOut()
    {
        using var context = CreateContext(DataSource.SQLServer, Configuration.AllOnNamed);

        var tables = context.GetService<IDesignTimeModel>().Model.GetEntityTypes()
            .Select(entity => entity.GetTableName())
            .ToList();

        tables.Should().NotContain("ScheduledJobs", "the job table lives in the Default database only");
        tables.Should().Contain("WebhookSubscriptions", "every other optional table follows its own source setting");
    }

    [Theory]
    [InlineData(DataSource.SQLServer)]
    [InlineData(DataSource.PostgreSQL)]
    [InlineData(DataSource.Sqlite)]
    public void AllOnDefault_ContributorsRegisteredInReverse_MatchTheSameGolden(DataSource engine)
    {
        // A host's AddX calls register the contributors in whatever order the host makes them, never
        // the design-time helper's. The model must not depend on that order within a phase.
        using var context = CreateContext(engine, Configuration.AllOnDefault, reverseContributors: true);

        AssertGolden(Serialize(context), $"{engine}.{nameof(Configuration.AllOnDefault)}");
    }

    private static ApplicationDbContext CreateContext(DataSource engine, Configuration configuration, bool reverseContributors = false)
    {
        string[] args = configuration == Configuration.AllOnNamed ? ["--datasource", NamedSource] : [];
        var (services, assemblyProvider, physical) = DesignTimeDbContextHelper.BuildDesignTimeServices(
            engine,
            args,
            options => Configure(options, engine, configuration));

        if (reverseContributors)
        {
            var contributors = services.Where(d => d.ServiceType == typeof(IModelContributor)).ToList();
            foreach (var descriptor in contributors)
            {
                services.Remove(descriptor);
            }

            contributors.Reverse();
            foreach (var descriptor in contributors)
            {
                ((ICollection<ServiceDescriptor>)services).Add(descriptor);
            }
        }

        var provider = services.BuildServiceProvider();

        return engine switch
        {
            DataSource.SQLServer => new SQLServerDbContext(
                new DbContextOptionsBuilder<SQLServerDbContext>().EnableServiceProviderCaching(false).Options,
                provider,
                assemblyProvider,
                physical),
            DataSource.PostgreSQL => new PostgreSQLDbContext(
                new DbContextOptionsBuilder<PostgreSQLDbContext>().EnableServiceProviderCaching(false).Options,
                provider,
                assemblyProvider,
                physical),
            DataSource.Sqlite => new SqliteDbContext(
                new DbContextOptionsBuilder<SqliteDbContext>().EnableServiceProviderCaching(false).Options,
                provider,
                assemblyProvider,
                physical),
            DataSource.CosmosDB or _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Not a relational engine."),
        };
    }

    private static void Configure(DesignTimeDbContextOptions options, DataSource engine, Configuration configuration)
    {
        // Never dialled: model building needs a provider, not a server.
        options.ConnectionStrings = engine switch
        {
            DataSource.SQLServer => new ConnectionStringSettings { SQLServerConnectionString = "Server=design;Database=ModelSnapshot;" },
            DataSource.PostgreSQL => new ConnectionStringSettings { PostgreSQLConnectionString = "Host=design;Database=modelsnapshot;Username=app" },
            DataSource.Sqlite or DataSource.CosmosDB or _ => new ConnectionStringSettings { SqliteConnectionString = "Data Source=model-snapshot.db" },
        };
        options.DataSources[NamedSource] = engine switch
        {
            DataSource.SQLServer => new DataSourceEntrySettings { SQLServerConnectionString = "Server=design;Database=ModelSnapshotNamed;" },
            DataSource.PostgreSQL => new DataSourceEntrySettings { PostgreSQLConnectionString = "Host=design;Database=modelsnapshotnamed;Username=app" },
            DataSource.Sqlite or DataSource.CosmosDB or _ => new DataSourceEntrySettings { SqliteConnectionString = "Data Source=model-snapshot-named.db" },
        };

        if (configuration == Configuration.None)
        {
            return;
        }

        options.EnableScheduler = true;
        options.EnableAuditTrail = true;
        options.EnableRefreshSessions = true;
        options.EnableStoredPermissionGrants = true;
        options.EnableViewAsGrants = true;
        options.EnableFeatureFlagOverrides = true;
        options.EnablePasskeys = true;
        options.EnableMachineClients = true;
        options.EnableWebhooks = true;
    }

    /// <summary>
    /// The design-time model (what a migration is diffed against) with every annotation, then its
    /// relational model (tables, columns, indexes, keys as the database sees them). The EF product
    /// version annotation is dropped so a patch bump of EF does not rewrite every golden.
    /// </summary>
    private static string Serialize(DbContext context)
    {
        var model = context.GetService<IDesignTimeModel>().Model;

        var builder = new StringBuilder()
            .AppendLine("== Model ==")
            .AppendLine(model.ToDebugString(MetadataDebugStringOptions.LongDefault))
            .AppendLine("== Relational model ==")
            .AppendLine(model.GetRelationalModel().ToDebugString(MetadataDebugStringOptions.LongDefault))

            // The debug string names a query filter's collection type, not its body, so the named
            // filters (soft delete, tenant) are written out separately.
            .AppendLine("== Query filters ==");
        foreach (var entity in model.GetEntityTypes().OrderBy(entity => entity.Name, StringComparer.Ordinal))
        {
            foreach (var filter in entity.GetDeclaredQueryFilters().OrderBy(filter => filter.Key, StringComparer.Ordinal))
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"{entity.ShortName()} [{filter.Key}]: {filter.Expression}");
            }
        }

        var text = builder.ToString().ReplaceLineEndings("\n");

        return string.Join(
            '\n',
            text.Split('\n').Where(line => !line.TrimStart().StartsWith("ProductVersion:", StringComparison.Ordinal)));
    }

    private static void AssertGolden(string actual, string name, [CallerFilePath] string callerPath = "")
    {
        // One golden per runtime: EF Core 10 and EF Core 11 render some metadata differently.
        var fileName = string.Create(CultureInfo.InvariantCulture, $"{name}.net{Environment.Version.Major}.model.txt");
        var goldenPath = Path.Combine(Path.GetDirectoryName(callerPath)!, fileName);

        if (string.Equals(Environment.GetEnvironmentVariable(UpdateVariable), "1", StringComparison.Ordinal))
        {
            File.WriteAllText(goldenPath, actual);
            return;
        }

        File.Exists(goldenPath).Should().BeTrue(
            $"the golden file {fileName} must exist; generate it with {UpdateVariable}=1 and review it");

        var expected = File.ReadAllText(goldenPath).ReplaceLineEndings("\n");
        actual.Should().Be(
            expected,
            "the framework's EF model changed; if the change is intended, regenerate the golden file with "
            + $"{UpdateVariable}=1 and review the diff");
    }
}
