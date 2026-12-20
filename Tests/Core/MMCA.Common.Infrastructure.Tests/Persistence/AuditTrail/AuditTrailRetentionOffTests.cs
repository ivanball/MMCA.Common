using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail;

/// <summary>
/// Retention can be switched off: <c>AuditTrail:RetentionDays = 0</c> means "never purge". The value
/// passes start-up validation, and the cleanup job then deletes nothing however old the rows are.
/// The 90-day window itself stays covered by
/// <c>AuditTrailCleanupJobTests.ExecuteAsync_DeletesOnlyRowsOlderThanRetention</c>.
/// </summary>
public sealed class AuditTrailRetentionOffTests : IDisposable
{
    private static readonly string[] SeededKeys = ["ten-years-old", "one-year-old", "yesterday"];

    private readonly FakeTimeProvider _timeProvider = AuditTrailTestHarness.CreateTimeProvider();
    private readonly AuditTrailTestContext _context;

    public AuditTrailRetentionOffTests()
    {
        _context = AuditTrailTestContext.Create(_timeProvider);

        // Move the clock years past the epoch, so every seeded row is far older than "now".
        _timeProvider.SetUtcNow(AuditTrailTestHarness.Epoch.AddYears(12));
    }

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task ExecuteAsync_RetentionZero_DeletesNothing_EvenRowsYearsOld()
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await SeedRowsAsync(
            ("ten-years-old", now.AddYears(-10)),
            ("one-year-old", now.AddDays(-400)),
            ("yesterday", now.AddDays(-1)));

        var job = CreateJob(new AuditTrailSettings { Enabled = true, RetentionDays = 0, DataSource = DataSource.Sqlite });
        await job.ExecuteAsync(TestContext.Current.CancellationToken);

        var remaining = await _context.TrailRows.AsNoTracking()
            .Select(r => r.EntityKey)
            .ToListAsync(TestContext.Current.CancellationToken);
        remaining.Should().BeEquivalentTo(
            SeededKeys,
            "a retention of 0 days means the trail is never purged");
    }

    [Fact]
    public void AddAuditTrail_RetentionZero_PassesStartUpValidation()
    {
        using var provider = BuildProvider("0");

        Func<AuditTrailSettings> act = () => provider.GetRequiredService<IOptions<AuditTrailSettings>>().Value;

        act.Should().NotThrow("0 is the documented 'never purge' value")
            .Which.RetentionDays.Should().Be(0);
    }

    // The range moves from 1..3650 to 0..3650: the values just outside it still fail.
    [Theory]
    [InlineData("-1")]
    [InlineData("3651")]
    public void AddAuditTrail_RetentionOutsideZeroTo3650_FailsStartUpValidation(string retentionDays)
    {
        using var provider = BuildProvider(retentionDays);

        Func<AuditTrailSettings> act = () => provider.GetRequiredService<IOptions<AuditTrailSettings>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    private static ServiceProvider BuildProvider(string retentionDays)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["AuditTrail:Enabled"] = "true",
                ["AuditTrail:RetentionDays"] = retentionDays,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddAuditTrail(configuration);
        return services.BuildServiceProvider();
    }

    private AuditTrailCleanupJob CreateJob(AuditTrailSettings settings)
    {
        var dbContextFactory = new Mock<IDbContextFactory>();
        dbContextFactory
            .Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>()))
            .Returns(_context);

        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse())
            .Returns([DataSourceKey.Default(DataSource.Sqlite)]);

        return new AuditTrailCleanupJob(
            dbContextFactory.Object,
            new FrameworkTableTargets(registry.Object, Mock.Of<IDataSourceResolver>()),
            NullLogger<AuditTrailCleanupJob>.Instance,
            Options.Create(settings),
            _timeProvider);
    }

    private async Task SeedRowsAsync(params (string Key, DateTime ChangedOn)[] rows)
    {
        foreach ((var key, var changedOn) in rows)
        {
            _context.TrailRows.Add(new AuditTrailEntry
            {
                EntityType = typeof(AuditedThing).FullName!,
                EntityKey = key,
                Operation = "Modified",
                ChangedOn = changedOn,
            });
        }

        await _context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
