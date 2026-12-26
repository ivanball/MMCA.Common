using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Testing.Fixtures;
using Xunit;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Testing.Tests.Fixtures;

/// <summary>
/// <see cref="SecondHostCopy{TEntryPoint}"/> over the framework's real registrations and tables on
/// SQLite. No hosted service runs: the test plays the processor, so it decides when claimed work ends.
/// </summary>
public sealed class SecondHostCopyTests : IAsyncLifetime
{
    private static readonly TimeSpan WorkTime = TimeSpan.FromMilliseconds(400);

    private readonly string _connectionString = $"Data Source=second-copy-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync(TestContext.Current.CancellationToken);
        await using var services = BuildServices();
        await InContextAsync(services, context => context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken));
    }

    public ValueTask DisposeAsync() => _keepAlive.DisposeAsync();

    [Fact]
    public async Task AClaimedOutboxRow_IsFinishedBeforeTheCopyStops()
    {
        await using var test = BuildServices();
        var row = Event(lockedUntil: DateTime.UtcNow.AddMinutes(5));
        await SaveAsync(test, row);
        bool? finishedAtStop = null;
        var copy = CopyThatStops(async () => finishedAtStop = await IsProcessedAsync<OutboxMessage>(test, m => m.Id == row.Id && m.ProcessedOn != null));

        var work = FinishAsync(() => InContextAsync(test, context => context.Set<OutboxMessage>()
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ProcessedOn, DateTime.UtcNow), TestContext.Current.CancellationToken)));
        await copy.DisposeAsync();
        await work;

        finishedAtStop.Should().BeTrue("a copy stopped in the middle of its work keeps that work claimed for the whole lease");
    }

    [Fact]
    public async Task AClaimedInternalCommand_IsFinishedBeforeTheCopyStops()
    {
        await using var test = BuildServices();
        var row = Command(claimedUntil: DateTime.UtcNow.AddMinutes(5));
        await SaveAsync(test, row);
        bool? finishedAtStop = null;
        var copy = CopyThatStops(async () => finishedAtStop = await IsProcessedAsync<InternalCommandMessage>(test, c => c.Id == row.Id && c.ProcessedOn != null));

        var work = FinishAsync(() => InContextAsync(test, context => context.Set<InternalCommandMessage>()
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ProcessedOn, DateTime.UtcNow), TestContext.Current.CancellationToken)));
        await copy.DisposeAsync();
        await work;

        finishedAtStop.Should().BeTrue();
    }

    [Fact]
    public async Task WorkThatIsNeverFinished_FailsWithItsNames_AndTheCopyStopsAnyway()
    {
        await using var test = BuildServices();
        await SaveAsync(
            test,
            Event(lockedUntil: DateTime.UtcNow.AddMinutes(5)),
            Command(claimedUntil: DateTime.UtcNow.AddMinutes(5)));
        var stopped = false;
        var copy = CopyThatStops(
            () =>
            {
                stopped = true;
                return Task.CompletedTask;
            },
            timeout: TimeSpan.FromMilliseconds(300));

        var act = async () => await copy.DisposeAsync();

        (await act.Should().ThrowAsync<TimeoutException>()).WithMessage("*Orders.OrderPlaced*Orders.SendReceipt*");
        stopped.Should().BeTrue("a host that is not disposed would go on working beside the next test");
    }

    // A row that is due and not claimed yet is one the copy may take in the next moment.
    [Fact]
    public async Task ADueRowNobodyHasClaimedYet_IsWaitedForToo()
    {
        await using var test = BuildServices();
        var row = Command(claimedUntil: null);
        await SaveAsync(test, row);
        bool? finishedAtStop = null;
        var copy = CopyThatStops(async () => finishedAtStop = await IsProcessedAsync<InternalCommandMessage>(test, c => c.Id == row.Id && c.ProcessedOn != null));

        var work = FinishAsync(() => InContextAsync(test, context => context.Set<InternalCommandMessage>()
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ProcessedOn, DateTime.UtcNow), TestContext.Current.CancellationToken)));
        await copy.DisposeAsync();
        await work;

        finishedAtStop.Should().BeTrue();
    }

    [Fact]
    public async Task ADueRowNobodyEverClaims_IsLeftToTheOtherCopy_WithoutAFailure()
    {
        await using var test = BuildServices();
        await SaveAsync(test, Event(lockedUntil: null));
        var stopped = false;
        var copy = CopyThatStops(
            () =>
            {
                stopped = true;
                return Task.CompletedTask;
            },
            timeout: TimeSpan.FromMilliseconds(300));

        await copy.DisposeAsync();

        stopped.Should().BeTrue();
    }

    [Fact]
    public async Task WorkThatIsDoneDeadOrNotDue_DoesNotHoldTheCopy()
    {
        await using var test = BuildServices();
        var lease = DateTime.UtcNow.AddMinutes(5);
        var done = Event(lease);
        done.ProcessedOn = DateTime.UtcNow;
        var dead = Command(lease);
        dead.DeadLetteredOn = DateTime.UtcNow;
        await SaveAsync(test, done, dead, Command(claimedUntil: null, scheduledOn: DateTime.UtcNow.AddHours(1)));
        var copy = CopyThatStops(static () => Task.CompletedTask, timeout: TimeSpan.FromMinutes(5));

        var stop = () => copy.DisposeAsync().AsTask();

        await stop.Should().CompleteWithinAsync(TimeSpan.FromSeconds(60));
    }

    // A host that does not drain a queue claims nothing in it: those rows are another host's.
    [Fact]
    public async Task ACopyThatDoesNotDrainTheQueue_IsNotHeldByIt()
    {
        await using var test = BuildServices();
        await SaveAsync(test, Command(claimedUntil: DateTime.UtcNow.AddMinutes(5)));
        var copy = CopyThatStops(
            static () => Task.CompletedTask,
            timeout: TimeSpan.FromMinutes(5),
            settings: new() { ["InternalCommands:Enabled"] = "false" });

        var stop = () => copy.DisposeAsync().AsTask();

        await stop.Should().CompleteWithinAsync(TimeSpan.FromSeconds(60));
    }

    private static OutboxMessage Event(DateTime? lockedUntil) => new()
    {
        EventType = "Orders.OrderPlaced",
        Payload = "{}",
        OccurredOn = DateTime.UtcNow.AddMinutes(-1),
        LockedUntil = lockedUntil,
        LockToken = lockedUntil is null ? null : Guid.NewGuid(),
    };

    private static InternalCommandMessage Command(DateTime? claimedUntil, DateTime? scheduledOn = null) => new()
    {
        CommandType = "Orders.SendReceipt",
        Payload = "{}",
        CreatedOn = DateTime.UtcNow.AddMinutes(-1),
        ScheduledOn = scheduledOn ?? DateTime.UtcNow.AddMinutes(-1),
        ClaimedUntil = claimedUntil,
        ClaimedBy = claimedUntil is null ? null : Guid.NewGuid(),
    };

    private static async Task FinishAsync(Func<Task> finish)
    {
        await Task.Delay(WorkTime, TestContext.Current.CancellationToken);
        await finish();
    }

    private static Task<int> SaveAsync(ServiceProvider services, params object[] rows) =>
        InContextAsync(services, context =>
        {
            context.AddRange(rows);
            return context.SaveChangesAsync(TestContext.Current.CancellationToken);
        });

    private static Task<bool> IsProcessedAsync<TRow>(ServiceProvider services, System.Linq.Expressions.Expression<Func<TRow, bool>> isProcessed)
        where TRow : class =>
        InContextAsync(services, context => context.Set<TRow>().AsNoTracking().AnyAsync(isProcessed, TestContext.Current.CancellationToken));

    private static async Task<T> InContextAsync<T>(ServiceProvider services, Func<ApplicationDbContext, Task<T>> read)
    {
        await using var scope = services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<IDbContextFactory>().GetDbContext(DataSourceKey.Default(DataSource.Sqlite)));
    }

    private SecondHostCopy<EntryPoint> CopyThatStops(
        Func<Task> onStop,
        TimeSpan? timeout = null,
        Dictionary<string, string?>? settings = null) =>
        new(new StoppingFactory(BuildServices(settings), onStop), timeout);

    private ServiceProvider BuildServices(Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:SqliteConnectionString"] = _connectionString,
                ["MessageBus:EnableOutbox"] = "true",
                ["Outbox:DataSource"] = nameof(DataSource.Sqlite),
                ["InternalCommands:DataSource"] = nameof(DataSource.Sqlite),
            })
            .AddInMemoryCollection(settings)
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration);
        services.AddMmcaApplicationPipeline(static _ => { });
        return services.BuildServiceProvider();
    }

    private sealed class EntryPoint;

    /// <summary>The copy: its services, and what the test wants to know at the moment it stops.</summary>
    private sealed class StoppingFactory(ServiceProvider services, Func<Task> onStop) : WebApplicationFactory<EntryPoint>
    {
        public override IServiceProvider Services => services;

        public override async ValueTask DisposeAsync()
        {
            await onStop();
            await services.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
