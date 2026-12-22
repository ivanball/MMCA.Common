using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Tests.Shared.Persistence;
using Testcontainers.MsSql;

namespace MMCA.Common.Infrastructure.SQLServer.Tests.Filtering;

/// <summary>The shared enumeration filter cases on a real SQL Server (see <see cref="EnumerationFilterTestsBase"/>).</summary>
[Collection(nameof(EnumerationFilterSqlServerGroup))]
public sealed class EnumerationFilterSqlServerTests(EnumerationFilterSqlServerFixture fixture)
    : EnumerationFilterTestsBase(fixture), IClassFixture<EnumerationFilterSqlServerFixture>
{
    protected override string IntegerColumnType => "int";

    protected override string TextColumnType => "nvarchar";
}

/// <summary>
/// Runs after the tier's parallel classes, never beside them. Each SQL Server takes about 5000 of the
/// kernel's asynchronous I/O contexts (fs.aio-max-nr, 65536 by default, shared by every container), and the
/// classes already start one server each in both target frameworks at once: one more per framework reached
/// the limit, and a server that cannot get its contexts exits while starting.
/// </summary>
[CollectionDefinition(nameof(EnumerationFilterSqlServerGroup), DisableParallelization = true)]
public sealed class EnumerationFilterSqlServerGroup;

/// <summary>One SQL Server container holding the ticket rows.</summary>
public sealed class EnumerationFilterSqlServerFixture : EnumerationFilterHostFixture
{
    // Same pinned image as SQLServerPersistenceTests, so the tier moves as one when the pin is bumped.
    private readonly MsSqlContainer _sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04").Build();

    protected override DataSource Engine => DataSource.SQLServer;

    protected override async Task<string> StartServerAsync(CancellationToken cancellationToken)
    {
        await _sqlServer.StartAsync(cancellationToken);

        // The container's string names master, where EnsureCreated would find tables and create none.
        return new SqlConnectionStringBuilder(_sqlServer.GetConnectionString())
        {
            InitialCatalog = "MmcaEnumerationFilters",
        }.ConnectionString;
    }

    protected override ValueTask StopServerAsync() => _sqlServer.DisposeAsync();
}

[UseDatabase("Default")]
internal sealed class FilterTicketSqlServerConfiguration : EntityTypeConfigurationSQLServer<FilterTicket, int>
{
    public override void Configure(EntityTypeBuilder<FilterTicket> builder)
    {
        base.Configure(builder);
        FilterTicket.Map(builder);
    }
}
