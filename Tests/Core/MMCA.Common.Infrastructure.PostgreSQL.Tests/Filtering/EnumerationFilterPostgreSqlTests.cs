using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Tests.Shared.Persistence;
using Testcontainers.PostgreSql;

namespace MMCA.Common.Infrastructure.PostgreSQL.Tests.Filtering;

/// <summary>The shared enumeration filter cases on a real PostgreSQL (see <see cref="EnumerationFilterTestsBase"/>).</summary>
public sealed class EnumerationFilterPostgreSqlTests(EnumerationFilterPostgreSqlFixture fixture)
    : EnumerationFilterTestsBase(fixture), IClassFixture<EnumerationFilterPostgreSqlFixture>
{
    protected override string IntegerColumnType => "integer";

    protected override string TextColumnType => "character varying";
}

/// <summary>One PostgreSQL container holding the ticket rows.</summary>
public sealed class EnumerationFilterPostgreSqlFixture : EnumerationFilterHostFixture
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    protected override DataSource Engine => DataSource.PostgreSQL;

    protected override async Task<string> StartServerAsync(CancellationToken cancellationToken)
    {
        await _postgres.StartAsync(cancellationToken);
        return _postgres.GetConnectionString();
    }

    protected override ValueTask StopServerAsync() => _postgres.DisposeAsync();
}

[UseDatabase("Default")]
internal sealed class FilterTicketPostgreSqlConfiguration : EntityTypeConfigurationPostgreSQL<FilterTicket, int>
{
    public override void Configure(EntityTypeBuilder<FilterTicket> builder)
    {
        base.Configure(builder);
        FilterTicket.Map(builder);
    }
}
