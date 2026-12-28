using Microsoft.EntityFrameworkCore.Design;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Design;

namespace MMCA.Common.Architecture.Tests.MigrationsSample;

/// <summary>
/// The factory of a Sales database that is not the app's default one: it has the change history, which goes
/// to every database, and the webhook subscriptions, which live here. The recurring jobs live in the default
/// database, so their flag stays off.
/// </summary>
public sealed class SalesDbContextFactory : IDesignTimeDbContextFactory<SQLServerDbContext>
{
    /// <inheritdoc />
    public SQLServerDbContext CreateDbContext(string[] args) =>
        DesignTimeDbContextHelper.CreateSqlServer(args, options =>
        {
            // The default database of the app beside the Sales one: a lone database would be the default itself.
            options.ConnectionStrings = new ConnectionStringSettings
            {
                SQLServerConnectionString = "Server=localhost;Database=Sample;Trusted_Connection=True",
            };
            options.UseSqlServerServiceDatabase(
                "Sales",
                "MMCA_TEST_MIGRATIONS_SAMPLE_CONNECTION_UNSET",
                "Sample_Sales",
                typeof(SalesDbContextFactory).Assembly);
            options.EnableAuditTrail = true;
            options.EnableWebhooks = true;
        });
}
