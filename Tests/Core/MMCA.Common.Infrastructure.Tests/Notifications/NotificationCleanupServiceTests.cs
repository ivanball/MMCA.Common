using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Notifications;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Domain.Notifications.UserNotifications;
using MMCA.Common.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Notifications;

/// <summary>
/// Coverage for the notification retention sweep (N2): which rows it retires, that it soft-deletes
/// (the auditable-row rule the sibling sweeps' batching helper enforces), its batching, and how
/// <c>AddNotificationInfrastructure(configuration)</c> binds its settings and gates its registration.
/// The retirement runs against a real SQLite context, so the set-based update and the NOT EXISTS
/// subquery are proved to translate.
/// </summary>
public sealed class NotificationCleanupServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = Now.AddDays(-90);

    private readonly SqliteConnection _connection;

    public NotificationCleanupServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        using var context = CreateContext();
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    // -- What is retired --
    [Fact]
    public async Task Retire_SoftDeletesInboxRowsPastTheCutoff_AndKeepsRecentOnes()
    {
        var (oldPush, recentPush) = await SeedAsync();

        var (inboxRows, _) = await RetireAsync();

        inboxRows.Should().Be(2);
        await using var verification = CreateContext();
        List<UserNotification> all = await verification.Set<UserNotification>().IgnoreQueryFilters().AsNoTracking().ToListAsync();
        all.Where(u => u.PushNotificationId == oldPush).Should().OnlyContain(u => u.IsDeleted && u.DeletedOn == Now);
        all.Where(u => u.PushNotificationId == recentPush).Should().OnlyContain(u => !u.IsDeleted);
        all.Should().HaveCount(4, "the sweep soft-deletes; it never erases an auditable row");
    }

    [Fact]
    public async Task Retire_RetiresANotificationOnlyOnceNoLiveInboxRowPointsAtIt()
    {
        var (oldPush, recentPush) = await SeedAsync();

        // An old notification that still has one recent inbox row (a late delivery page) stays.
        await using (var context = CreateContext())
        {
            context.Add(Stamped(UserNotification.Create(9, oldPush).Value!, Now.AddDays(-1)));
            await context.SaveChangesAsync();
        }

        var (_, notifications) = await RetireAsync();

        notifications.Should().Be(0);
        await using var verification = CreateContext();
        (await verification.Set<PushNotification>().AsNoTracking().Select(p => p.Id).ToListAsync())
            .Should().BeEquivalentTo([oldPush, recentPush]);
    }

    [Fact]
    public async Task Retire_RetiresAnOldNotificationWhoseInboxRowsAreAllRetired()
    {
        var (oldPush, recentPush) = await SeedAsync();

        var (_, notifications) = await RetireAsync();

        notifications.Should().Be(1);
        await using var verification = CreateContext();
        (await verification.Set<PushNotification>().AsNoTracking().Select(p => p.Id).ToListAsync())
            .Should().Equal(recentPush);
        (await verification.Set<PushNotification>().IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == oldPush))
            .DeletedOn.Should().Be(Now);
    }

    [Fact]
    public async Task Retire_InSmallBatches_RetiresEveryRow_AndASecondSweepFindsNothing()
    {
        await using (var context = CreateContext())
        {
            var push = Stamped(PushNotification.Create("Old", "Body", sentByUserId: 1, recipientCount: 5).Value!, Now.AddDays(-200));
            context.Add(push);
            await context.SaveChangesAsync();
            for (var userId = 1; userId <= 5; userId++)
            {
                context.Add(Stamped(UserNotification.Create(userId, push.Id).Value!, Now.AddDays(-200)));
            }

            await context.SaveChangesAsync();
        }

        var first = await RetireAsync(batchSize: 2);
        var second = await RetireAsync(batchSize: 2);

        first.Should().Be((5, 1));
        second.Should().Be((0, 0), "the soft-delete filter keeps retired rows out of every later batch");
    }

    // -- Registration --
    [Fact]
    public void AddNotificationInfrastructure_ByDefault_RegistersTheSweep_WithConservativeSettings()
    {
        var services = new ServiceCollection();

        services.AddNotificationInfrastructure(Configuration());

        services.Should().ContainSingle(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(NotificationCleanupService));
        using var provider = services.BuildServiceProvider();
        NotificationSettings settings = provider.GetRequiredService<IOptions<NotificationSettings>>().Value;
        settings.RetentionEnabled.Should().BeTrue();
        settings.RetentionDays.Should().Be(90);
        settings.DeliveryPageSize.Should().Be(500);
    }

    [Fact]
    public void AddNotificationInfrastructure_WithRetentionDisabled_DoesNotRegisterTheSweep()
    {
        var services = new ServiceCollection();

        services.AddNotificationInfrastructure(Configuration(("Notifications:RetentionEnabled", "false")));

        services.Should().NotContain(d => d.ImplementationType == typeof(NotificationCleanupService));
    }

    [Fact]
    public void AddNotificationInfrastructure_BindsTheSection()
    {
        var services = new ServiceCollection();

        services.AddNotificationInfrastructure(Configuration(
            ("Notifications:RetentionDays", "30"),
            ("Notifications:DeliveryPageSize", "200")));

        using var provider = services.BuildServiceProvider();
        NotificationSettings settings = provider.GetRequiredService<IOptions<NotificationSettings>>().Value;
        settings.RetentionDays.Should().Be(30);
        settings.DeliveryPageSize.Should().Be(200);
    }

    [Fact]
    public void AddNotificationInfrastructure_WithAnOutOfRangeValue_FailsValidation()
    {
        var services = new ServiceCollection();

        services.AddNotificationInfrastructure(Configuration(("Notifications:DeliveryPageSize", "0")));

        using var provider = services.BuildServiceProvider();
        Action act = () => _ = provider.GetRequiredService<IOptions<NotificationSettings>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*DeliveryPageSize*");
    }

    // -- Service guards --
    [Fact]
    public async Task ExecuteAsync_WhenRetentionIsDisabled_ExitsWithoutOpeningAScope()
    {
        var scopeFactory = new Mock<IServiceScopeFactory>();
        using var sut = new NotificationCleanupService(
            scopeFactory.Object,
            NullLogger<NotificationCleanupService>.Instance,
            Options.Create(new NotificationSettings { RetentionEnabled = false }),
            TimeProvider.System);

        await sut.StartAsync(CancellationToken.None);
        await sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        await sut.StopAsync(CancellationToken.None);

        sut.ExecuteTask.IsCompletedSuccessfully.Should().BeTrue();
        scopeFactory.Verify(f => f.CreateScope(), Times.Never);
    }

    [Fact]
    public async Task Purge_WhenTheHostMapsNoNotificationTables_ReturnsWithoutTouchingADatabase()
    {
        var registry = new Mock<IEntityDataSourceRegistry>();
        DataSourceKey none = default!;
        registry.Setup(r => r.TryGetDataSourceKey(It.IsAny<string>(), out none)).Returns(false);
        var services = new ServiceCollection();
        services.AddScoped(_ => registry.Object);
        await using var provider = services.BuildServiceProvider();
        using var sut = new NotificationCleanupService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<NotificationCleanupService>.Instance,
            Options.Create(new NotificationSettings()),
            TimeProvider.System);

        Func<Task> act = () => sut.PurgeAsync(CancellationToken.None);

        await act.Should().NotThrowAsync("no IDbContextFactory is registered, so reaching one would throw");
    }

    // -- Helpers --
    private async Task<(int InboxRows, int Notifications)> RetireAsync(int batchSize = NotificationCleanupService.BatchSize)
    {
        await using var context = CreateContext();
        return await NotificationCleanupService.RetireAsync(context, Cutoff, Now, batchSize, CancellationToken.None);
    }

    /// <summary>Seeds one old and one recent notification, each with two inbox rows of its own age.</summary>
    private async Task<(PushNotificationIdentifierType OldPush, PushNotificationIdentifierType RecentPush)> SeedAsync()
    {
        await using var context = CreateContext();
        var oldPush = Stamped(PushNotification.Create("Old", "Body", sentByUserId: 1, recipientCount: 2).Value!, Now.AddDays(-120));
        var recentPush = Stamped(PushNotification.Create("Recent", "Body", sentByUserId: 1, recipientCount: 2).Value!, Now.AddDays(-10));
        context.AddRange(oldPush, recentPush);
        await context.SaveChangesAsync();

        context.AddRange(
            Stamped(UserNotification.Create(1, oldPush.Id).Value!, Now.AddDays(-120)),
            Stamped(UserNotification.Create(2, oldPush.Id).Value!, Now.AddDays(-120)),
            Stamped(UserNotification.Create(1, recentPush.Id).Value!, Now.AddDays(-10)),
            Stamped(UserNotification.Create(2, recentPush.Id).Value!, Now.AddDays(-10)));
        await context.SaveChangesAsync();

        return (oldPush.Id, recentPush.Id);
    }

    /// <summary>Sets the audit stamp the interceptor would set, through EF's property access.</summary>
    private T Stamped<T>(T entity, DateTime createdOn)
        where T : class
    {
        using var context = CreateContext();
        context.Entry(entity).Property("CreatedOn").CurrentValue = createdOn;
        return entity;
    }

    private RetentionTestContext CreateContext() =>
        new(new DbContextOptionsBuilder<RetentionTestContext>().UseSqlite(_connection).Options);

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    /// <summary>
    /// The two notification aggregates with the soft-delete filter every host applies. The production
    /// configurations are SQL Server specific (schemas plus bracketed filtered indexes), so the mapping
    /// is declared here, as <c>MarkAllNotificationsReadHandlerTrackingTests</c> does.
    /// </summary>
    private sealed class RetentionTestContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PushNotification>(b =>
            {
                b.HasKey(e => e.Id);
                b.Property(e => e.Id).ValueGeneratedOnAdd();
                b.HasQueryFilter(e => !e.IsDeleted);
            });
            modelBuilder.Entity<UserNotification>(b =>
            {
                b.HasKey(e => e.Id);
                b.Property(e => e.Id).ValueGeneratedOnAdd();
                b.HasQueryFilter(e => !e.IsDeleted);
            });
        }
    }
}
