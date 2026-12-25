using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Domain.Notifications.UserNotifications;
using MMCA.Common.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Persistence.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Tenancy;

/// <summary>
/// The retention sweeps whose table lives in one source reach every copy of it: the shared database
/// and the database of a tenant that keeps its own. The host is composed as an app composes it, over
/// two real SQLite databases, so what routes a sweep to the tenant's database is the production code.
/// </summary>
public sealed class TenantOwnedDatabaseSweepTests : IDisposable
{
    private const string Acme = "acme";
    private const UserIdentifierType UserId = 7;

    private static readonly DateTimeOffset Now = new(2026, 12, 25, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Old = Now.UtcDateTime.AddDays(-200);
    private static readonly DataSourceKey Source = DataSourceKey.Default(DataSource.Sqlite);

    private readonly string _shared = Database("shared");
    private readonly string _acme = Database("acme");
    private readonly SqliteConnection _keepShared;
    private readonly SqliteConnection _keepAcme;

    public TenantOwnedDatabaseSweepTests()
    {
        _keepShared = Open(_shared);
        _keepAcme = Open(_acme);
    }

    public void Dispose()
    {
        _keepShared.Dispose();
        _keepAcme.Dispose();
    }

    [Fact]
    public async Task RefreshSessions_AreDeletedFromTheSharedDatabaseAndFromTheTenantsOwn()
    {
        await using var host = await CreateHostAsync();
        await SeedInBothAsync(host, _ => Session("dead", Old), _ => Session("live", Now.UtcDateTime));

        await Sweep<RefreshSessionCleanupService>(host).PurgeAsync(TestContext.Current.CancellationToken);

        (await CountInBothAsync<RefreshSession>(host)).Should().Be((1, 1), "only the live session of each database is left");
    }

    [Fact]
    public async Task RefreshSessions_WhenTheSharedDatabaseFails_AreStillDeletedFromTheTenantsOwn()
    {
        await using var host = await CreateHostAsync();
        await SeedInBothAsync(host, _ => Session("dead", Old));
        await ExecuteAsync(_keepShared, "ALTER TABLE \"RefreshSessions\" RENAME TO \"Elsewhere\"");

        await Sweep<RefreshSessionCleanupService>(host).PurgeAsync(TestContext.Current.CancellationToken);

        await ExecuteAsync(_keepShared, "ALTER TABLE \"Elsewhere\" RENAME TO \"RefreshSessions\"");
        (await CountInBothAsync<RefreshSession>(host)).Should().Be((1, 0));
    }

    [Fact]
    public async Task Notifications_AreRetiredInTheSharedDatabaseAndInTheTenantsOwn()
    {
        await using var host = await CreateHostAsync();
        await SeedInBothAsync(host, _ => PushNotification.Create("Old", "Body", sentByUserId: UserId, recipientCount: 1).Value!);
        await SeedInBothAsync(host, context => UserNotification.Create(UserId, context.Set<PushNotification>().Single().Id).Value!);
        foreach (var connection in new[] { _keepShared, _keepAcme })
        {
            await ExecuteAsync(connection, "UPDATE \"PushNotification\" SET \"CreatedOn\" = '2026-01-01 00:00:00'");
            await ExecuteAsync(connection, "UPDATE \"UserNotification\" SET \"CreatedOn\" = '2026-01-01 00:00:00'");
        }

        await Sweep<NotificationCleanupService>(host).PurgeAsync(TestContext.Current.CancellationToken);

        (await CountInBothAsync<UserNotification>(host)).Should().Be((0, 0));
        (await CountInBothAsync<PushNotification>(host)).Should().Be((0, 0));
    }

    [Fact]
    public async Task ViewAsGrants_AreDeletedFromTheSharedDatabaseAndFromTheTenantsOwn()
    {
        await using var host = await CreateHostAsync();
        await SeedInBothAsync(
            host,
            _ => Grant(Old),
            _ => Grant(Now.UtcDateTime.AddDays(-1)));

        await using (var scope = host.CreateAsyncScope())
        {
            foreach (var job in scope.ServiceProvider.GetServices<IScheduledJob>())
            {
                await job.ExecuteAsync(TestContext.Current.CancellationToken);
            }
        }

        (await CountInBothAsync<ViewAsGrant>(host)).Should().Be((1, 1), "only the recent grant of each database is left");
    }

    // ---- Host ----
    private async Task<ServiceProvider> CreateHostAsync()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:SqliteConnectionString"] = _shared,
                ["RefreshSessions:Enabled"] = "true",
                ["ViewAs:Enabled"] = "true",
                ["AuditTrail:Enabled"] = "true",
                ["Scheduler:Enabled"] = "true",
                ["Tenancy:Enabled"] = "true",
                [$"Tenancy:Tenants:{Acme}:DataSources:Default:SqliteConnectionString"] = _acme,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        services.AddApplication();
        services.AddInfrastructure(configuration);
        services.AddNotificationInfrastructure(configuration);
        services.AddMultiTenancy(configuration);
        services.AddAuditTrail(configuration);
        services.AddScheduledJobs(configuration);

        var host = services.BuildServiceProvider();
        foreach (var tenant in new[] { null, Acme })
        {
            using var scope = Scope(host, tenant);
            await Context(scope).Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        }

        return host;
    }

    private static T Sweep<T>(ServiceProvider host)
        where T : IHostedService =>
        host.GetServices<IHostedService>().OfType<T>().Single();

    private static IServiceScope Scope(ServiceProvider host, string? tenant) =>
        host.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(new TenantDataSourceTarget(Source, tenant));

    private static ApplicationDbContext Context(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IDbContextFactory>().GetDbContext(Source);

    // ---- Rows ----
    private static RefreshSession Session(string token, DateTime createdAt) =>
        RefreshSession.Create(UserId, token, createdAt, createdAt.AddDays(7)).Value!;

    private static ViewAsGrant Grant(DateTime grantedAt) =>
        ViewAsGrant.Create(staffUserId: 1, targetUserId: UserId, "Ticket 4411: schedule missing", grantedAt, TimeSpan.FromMinutes(15)).Value!;

    private static async Task SeedInBothAsync(ServiceProvider host, params Func<ApplicationDbContext, object>[] rows)
    {
        foreach (var tenant in new[] { null, Acme })
        {
            using var scope = Scope(host, tenant);
            var context = Context(scope);
            context.AddRange(rows.Select(row => row(context)));
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
    }

    private static async Task<(int Shared, int Tenant)> CountInBothAsync<T>(ServiceProvider host)
        where T : class
    {
        var counts = new List<int>(2);
        foreach (var tenant in new[] { null, Acme })
        {
            using var scope = Scope(host, tenant);
            counts.Add(await Context(scope).Set<T>().CountAsync(TestContext.Current.CancellationToken));
        }

        return (counts[0], counts[1]);
    }

    private static string Database(string name) =>
        $"Data Source=sweep-{name}-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private static SqliteConnection Open(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Constant statements of this test
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
