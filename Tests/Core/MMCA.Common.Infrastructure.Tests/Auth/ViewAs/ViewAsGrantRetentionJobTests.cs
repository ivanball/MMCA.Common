using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

namespace MMCA.Common.Infrastructure.Tests.Auth.ViewAs;

/// <summary>
/// The privacy promise about support access (ADR-137): a view-as record is deleted
/// <c>ViewAs:RetentionDays</c> after the view started, by the scheduled jobs alone. A host is composed
/// as an app composes it (<c>AddInfrastructure</c>, <c>AddAuditTrail</c>, <c>AddScheduledJobs</c>) over
/// a real SQLite database, and every job it registers runs once, so the tests do not care which job
/// does the deleting. No test starts a view.
/// </summary>
public sealed class ViewAsGrantRetentionJobTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 3, 0, 0, TimeSpan.Zero);

    private readonly string _connectionString = $"Data Source=view-as-retention-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly SqliteConnection _keepAlive;

    public ViewAsGrantRetentionJobTests()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
    }

    public void Dispose() => _keepAlive.Dispose();

    [Fact]
    public async Task ScheduledJobs_DeleteGrantsOlderThanTheRetention_AndKeepNewerOnes()
    {
        await using var host = CreateHost();
        await SeedAsync(host, 91, 400, 89, 0);

        await RunScheduledJobsAsync(host);

        (await RemainingAgesAsync(host)).Should().Equal([0, 89], "90 days from the start of the view, then deleted");
    }

    [Fact]
    public async Task ScheduledJobs_HonorTheConfiguredViewAsRetention_NotTheChangeHistorys()
    {
        await using var host = CreateHost(("ViewAs:RetentionDays", "30"), ("AuditTrail:RetentionDays", "365"));
        await SeedAsync(host, 31, 29);

        await RunScheduledJobsAsync(host);

        (await RemainingAgesAsync(host)).Should().Equal(29);
    }

    // Keeping the change history for ever, or not recording one, is a choice about the change history.
    [Theory]
    [InlineData("AuditTrail:RetentionDays", "0")]
    [InlineData("AuditTrail:Enabled", "false")]
    public async Task ScheduledJobs_WhenTheChangeHistoryIsNotPurged_StillDeleteOldGrants(string key, string value)
    {
        await using var host = CreateHost((key, value));
        await SeedAsync(host, 91, 89);

        await RunScheduledJobsAsync(host);

        (await RemainingAgesAsync(host)).Should().Equal(89);
    }

    // View-as off, and on without the grant store (every service but Identity): there is no grant table.
    [Theory]
    [InlineData("ViewAs:Enabled", "false")]
    [InlineData("ViewAs:HostsGrantStore", "false")]
    public async Task ScheduledJobs_OnAHostWithoutTheGrantTable_StillRun(string key, string value)
    {
        await using var host = CreateHost((key, value));
        await using (var scope = host.CreateAsyncScope())
        {
            var context = Context(scope);
            context.Model.FindEntityType(typeof(ViewAsGrant)).Should().BeNull();
            await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        }

        var run = async () => await RunScheduledJobsAsync(host);

        await run.Should().NotThrowAsync();
    }

    private ServiceProvider CreateHost(params (string Key, string Value)[] overrides)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:SqliteConnectionString"] = _connectionString,
            ["ViewAs:Enabled"] = "true",
            ["AuditTrail:Enabled"] = "true",
            ["Scheduler:Enabled"] = "true",
        };
        foreach (var (key, value) in overrides)
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        services.AddApplication();
        services.AddInfrastructure(configuration);
        services.AddAuditTrail(configuration);
        services.AddScheduledJobs(configuration);
        return services.BuildServiceProvider();
    }

    private static ApplicationDbContext Context(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IDbContextFactory>().GetDbContext(DataSourceKey.Default(DataSource.Sqlite));

    /// <summary>One grant per age: a view started that many days ago (and one minute, so an age is never the exact cutoff).</summary>
    private static async Task SeedAsync(ServiceProvider host, params int[] agesInDays)
    {
        await using var scope = host.CreateAsyncScope();
        var context = Context(scope);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        context.Set<ViewAsGrant>().AddRange(agesInDays.Select(age => ViewAsGrant.Create(
            staffUserId: 1,
            targetUserId: 10,
            "Ticket 4411: schedule missing",
            Now.UtcDateTime.AddDays(-age).AddMinutes(-1),
            TimeSpan.FromMinutes(15)).Value!));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Runs every registered job once, each in its own scope as the runner does.</summary>
    private static async Task RunScheduledJobsAsync(ServiceProvider host)
    {
        await using var listing = host.CreateAsyncScope();
        Type[] jobs = [.. listing.ServiceProvider.GetServices<IScheduledJob>().Select(j => j.GetType())];
        jobs.Should().NotBeEmpty("the host registers the change-history cleanup");

        foreach (var job in jobs)
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetServices<IScheduledJob>()
                .Single(j => j.GetType() == job)
                .ExecuteAsync(TestContext.Current.CancellationToken);
        }
    }

    private static async Task<IReadOnlyList<int>> RemainingAgesAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        var startedAt = await Context(scope).Set<ViewAsGrant>()
            .AsNoTracking()
            .Select(g => g.GrantedAt)
            .ToListAsync(TestContext.Current.CancellationToken);
        return [.. startedAt.Select(at => (int)(Now.UtcDateTime - at).TotalDays).Order()];
    }
}
