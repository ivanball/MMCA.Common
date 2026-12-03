using System.Data.Common;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Scheduling;
using Moq;
using static MMCA.Common.Infrastructure.Tests.Scheduling.SchedulerTestHarness;

namespace MMCA.Common.Infrastructure.Tests.Scheduling;

/// <summary>
/// MOD-203: the outcome stamp of a completed job is retried once, and a stamp that fails twice is
/// logged rather than thrown, so the cycle goes on to the next due job instead of abandoning it.
/// </summary>
public sealed class ScheduledJobRunnerStampRetryTests
{
    private const string HourlyCron = "0 * * * *";

    [Fact]
    public async Task RunCycleAsync_StampFailsOnce_RetriesAndRecordsTheOutcome()
    {
        var timeProvider = new FakeTimeProvider(Epoch);
        var interceptor = new FailingStampInterceptor(failures: 1);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var context = SchedulerTestContext.Create(connection, interceptor);

        var job = new DelegateScheduledJob("nightly", HourlyCron);
        var (runner, scopeServices, logger) = CreateRunner(context, EnabledSettings(), timeProvider, job);
        await using var scope = scopeServices;
        using var service = runner;

        await runner.RunCycleAsync(TestContext.Current.CancellationToken);
        timeProvider.Advance(TimeSpan.FromHours(1));
        await FakeClockLoop.AdvanceUntilAsync(
            timeProvider,
            ScheduledJobRunner.StampRetryDelay,
            runner.RunCycleAsync(TestContext.Current.CancellationToken));

        interceptor.StampAttempts.Should().Be(2, "the failed stamp is retried exactly once");
        var row = await LoadAsync(context, "nightly");
        row.LastOutcome.Should().Be("Succeeded");
        row.LockToken.Should().BeNull("the retried stamp released the claim");
        row.NextRunOn.Should().BeAfter(EpochUtc.AddHours(1));
        VerifyLogged(logger, LogLevel.Warning, "LogStampRetrying");
    }

    [Fact]
    public async Task RunCycleAsync_StampFailsTwice_LogsAnErrorAndStillRunsTheNextDueJob()
    {
        var timeProvider = new FakeTimeProvider(Epoch);
        var interceptor = new FailingStampInterceptor(failures: 2);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var context = SchedulerTestContext.Create(connection, interceptor);

        var first = new DelegateScheduledJob("first", HourlyCron);
        var second = new DelegateScheduledJob("second", HourlyCron);
        var (runner, scopeServices, logger) = CreateRunner(context, EnabledSettings(), timeProvider, first, second);
        await using var scope = scopeServices;
        using var service = runner;

        await runner.RunCycleAsync(TestContext.Current.CancellationToken);
        timeProvider.Advance(TimeSpan.FromHours(1));
        await FakeClockLoop.AdvanceUntilAsync(
            timeProvider,
            ScheduledJobRunner.StampRetryDelay,
            runner.RunCycleAsync(TestContext.Current.CancellationToken));

        first.ExecutionCount.Should().Be(1);
        second.ExecutionCount.Should().Be(1, "a stamp failure on one job must not abandon the rest of the cycle");
        var rows = await context.Set<ScheduledJobEntry>().AsNoTracking()
            .ToListAsync(TestContext.Current.CancellationToken);
        rows.Count(r => r.LockToken is not null).Should().Be(1, "the job whose stamp failed twice keeps its lease");
        rows.Count(r => r.LastOutcome == "Succeeded").Should().Be(1);
        VerifyLogged(logger, LogLevel.Error, "LogStampFailed");
    }

    private static async Task<ScheduledJobEntry> LoadAsync(
        MMCA.Common.Infrastructure.Persistence.DbContexts.ApplicationDbContext context,
        string jobName)
    {
        var row = await context.Set<ScheduledJobEntry>().AsNoTracking()
            .SingleOrDefaultAsync(e => e.JobName == jobName, TestContext.Current.CancellationToken);
        row.Should().NotBeNull();
        return row;
    }

    private static void VerifyLogged(Mock<ILogger<ScheduledJobRunner>> logger, LogLevel level, string eventName) =>
        logger.Verify(
            l => l.Log(
                level,
                It.Is<EventId>(e => e.Name == eventName),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);

    /// <summary>Fails the first <paramref name="failures"/> outcome stamps (the UPDATE writing LastOutcome).</summary>
    private sealed class FailingStampInterceptor(int failures) : DbCommandInterceptor
    {
        private int _remaining = failures;

        public int StampAttempts { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"LastOutcome\"", StringComparison.Ordinal))
            {
                StampAttempts++;
                if (_remaining > 0)
                {
                    _remaining--;
                    throw new InvalidOperationException("stamp blip");
                }
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
