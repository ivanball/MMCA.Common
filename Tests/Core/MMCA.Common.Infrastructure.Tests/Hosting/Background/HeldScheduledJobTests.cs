using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Scheduling;
using MMCA.Common.Infrastructure.Tests.Scheduling;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// The scheduler under a hold: no schedule row is written and no job runs, and the same running
/// scheduler registers and runs once the hold ends.
/// </summary>
public sealed class HeldScheduledJobTests : IDisposable
{
    private readonly FakeTimeProvider _clock = new(SchedulerTestHarness.Epoch);
    private readonly SqliteConnection _connection;
    private readonly SchedulerTestHarness.SchedulerTestContext _context;
    private readonly DelegateScheduledJob _job = new("held-job", "* * * * *");

    public HeldScheduledJobTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = SchedulerTestHarness.SchedulerTestContext.Create(_connection);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task WhileHeld_NoScheduleRowIsWritten_AndAfterwardsTheJobRunsWithoutARestart()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.ScheduledJobs);
        var contexts = new Mock<IDbContextFactory>();
        contexts.Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>())).Returns(_context);
        await using var services = new ServiceCollection()
            .AddScoped(_ => contexts.Object)
            .AddScoped<IScheduledJob>(_ => _job)
            .AddSingleton<IBackgroundWorkHold>(hold)
            .BuildServiceProvider();
        using var runner = new ScheduledJobRunner(
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ScheduledJobRunner>.Instance,
            Options.Create(SchedulerTestHarness.EnabledSettings()),
            new DefaultDataSourceResolver(),
            _clock);

        await HeldLoop.StartAndAskAsync(runner, _clock, hold);

        contexts.Invocations.Should().BeEmpty("a held scheduler registers no schedule and claims no job");
        (await _context.Set<ScheduledJobEntry>().CountAsync(Ct)).Should().Be(0);
        _job.ExecutionCount.Should().Be(0);

        hold.Held = BackgroundWorkKinds.All & ~BackgroundWorkKinds.ScheduledJobs;
        await HeldLoop.UntilAskedAsync(_clock, hold, 6);
        await runner.StopAsync(Ct);

        _context.ChangeTracker.Clear();
        (await _context.Set<ScheduledJobEntry>().CountAsync(Ct)).Should().Be(1);
        _job.ExecutionCount.Should().BePositive("the running scheduler goes on when its kind is released");
    }
}
