using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Scheduling;
using Moq;
using static MMCA.Common.Infrastructure.Tests.Scheduling.SchedulerTestHarness;

namespace MMCA.Common.Infrastructure.Tests.Scheduling;

/// <summary>
/// A cron expression or a job name longer than its column costs that one job, never the others.
/// SQLite ignores declared lengths, so triggers refuse what SQL Server and PostgreSQL would refuse.
/// </summary>
public sealed class ScheduledJobRunnerColumnLengthTests : IAsyncLifetime
{
    private const string FiveMinuteCron = "*/5 * * * *";

    // A valid schedule: every minute of the hour written out, 171 characters.
    private static readonly string TooLongCron = string.Join(',', Enumerable.Range(0, 60)) + " * * * *";

    private readonly FakeTimeProvider _timeProvider = new(Epoch);
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private SchedulerTestContext _context = null!;

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(TestContext.Current.CancellationToken);
        _context = SchedulerTestContext.Create(_connection);
        foreach (var operation in new[] { "INSERT", "UPDATE" })
        {
            await using var trigger = _connection.CreateCommand();
            trigger.CommandText =
                $"CREATE TRIGGER RefuseLong{operation} BEFORE {operation} ON ScheduledJobs "
                + "WHEN length(NEW.CronExpression) > 128 OR length(NEW.JobName) > 128 "
                + "BEGIN SELECT RAISE(ABORT, 'String or binary data would be truncated'); END";
            await trigger.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ANewJobWithATooLongExpression_IsParked_AndTheOthersRun()
    {
        var tooLong = new DelegateScheduledJob("too-long", TooLongCron);
        var healthy = new DelegateScheduledJob("healthy", FiveMinuteCron);

        var errors = await RunTwoCyclesAsync(EnabledSettings(), tooLong, healthy);

        healthy.ExecutionCount.Should().Be(1, "one schedule that does not fit must not stop the other jobs in the host");
        tooLong.ExecutionCount.Should().Be(0);
        await ShouldBeParkedAsync("too-long");
        errors.Should().ContainSingle("the row is written once, not in every cycle")
            .Which.Should().Contain("too-long").And.Contain($"{TooLongCron.Length}").And.Contain("128");
    }

    [Fact]
    public async Task AnExpressionChangedToATooLongOne_IsParked_AndTheOthersRun()
    {
        await RunTwoCyclesAsync(EnabledSettings(), new DelegateScheduledJob("changed", FiveMinuteCron));
        var changed = new DelegateScheduledJob("changed", TooLongCron);
        var healthy = new DelegateScheduledJob("healthy", FiveMinuteCron);

        await RunTwoCyclesAsync(EnabledSettings(), changed, healthy);

        healthy.ExecutionCount.Should().Be(1);
        changed.ExecutionCount.Should().Be(0);
        await ShouldBeParkedAsync("changed");
    }

    [Fact]
    public async Task ATooLongConfiguredOverride_IsParked_AndTheOthersRun()
    {
        var settings = EnabledSettings();
        settings.Jobs["overridden"] = new ScheduledJobOverrideSettings { Cron = TooLongCron };
        var overridden = new DelegateScheduledJob("overridden", FiveMinuteCron);
        var healthy = new DelegateScheduledJob("healthy", FiveMinuteCron);

        await RunTwoCyclesAsync(settings, overridden, healthy);

        healthy.ExecutionCount.Should().Be(1);
        overridden.ExecutionCount.Should().Be(0);
        await ShouldBeParkedAsync("overridden");
    }

    // The first 128 characters of this one are a valid schedule by themselves, so storing the cut text
    // would make the correction to exactly that schedule look like "nothing changed".
    [Fact]
    public async Task ACorrectedExpression_IsTakenOver_EvenWhenItIsTheStartOfTheTooLongOne()
    {
        var corrected = "*/5 * * * " + new string('*', 1).PadLeft(118, ' ');
        corrected.Length.Should().Be(128);
        await RunTwoCyclesAsync(EnabledSettings(), new DelegateScheduledJob("corrected", corrected + "/1"));
        await ShouldBeParkedAsync("corrected");
        var job = new DelegateScheduledJob("corrected", corrected);

        await RunTwoCyclesAsync(EnabledSettings(), job);

        job.ExecutionCount.Should().Be(1, "a correction always takes the job out of its parking place");
        (await LoadAsync("corrected")).CronExpression.Should().Be(corrected);
    }

    [Fact]
    public async Task ATooLongJobName_IsLeftOutWithAnErrorLine_AndTheOthersRun()
    {
        var name = new string('n', 129);
        var unnamed = new DelegateScheduledJob(name, FiveMinuteCron);
        var healthy = new DelegateScheduledJob("healthy", FiveMinuteCron);

        var errors = await RunTwoCyclesAsync(EnabledSettings(), unnamed, healthy);

        healthy.ExecutionCount.Should().Be(1);
        unnamed.ExecutionCount.Should().Be(0);
        (await _context.Set<ScheduledJobEntry>().AsNoTracking().Select(e => e.JobName).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal("healthy");
        errors[0].Should().Contain(name).And.Contain("129").And.Contain("128");
    }

    [Fact]
    public async Task AnExpressionAndANameThatJustFit_AreScheduled()
    {
        var name = new string('n', 128);
        var cron = "*/5 * * * " + new string('*', 1).PadLeft(118, ' ');
        var job = new DelegateScheduledJob(name, cron);

        await RunTwoCyclesAsync(EnabledSettings(), job);

        job.ExecutionCount.Should().Be(1);
    }

    /// <summary>One cycle that registers, then one an hour later in which every five-minute job is due.</summary>
    /// <returns>The text of every line logged at Error.</returns>
    private async Task<List<string>> RunTwoCyclesAsync(SchedulerSettings settings, params DelegateScheduledJob[] jobs)
    {
        var (runner, scopeServices, logger) = CreateRunner(_context, settings, _timeProvider, jobs);

        // Rendered inside the call: the generated logging methods clear their state right after it.
        List<string> errors = [];
        logger
            .Setup(l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(call =>
                errors.Add($"{(call.Arguments[4] as Delegate)?.DynamicInvoke(call.Arguments[2], call.Arguments[3])}")));

        await using (scopeServices)
        {
            using var service = runner;
            await runner.RunCycleAsync(TestContext.Current.CancellationToken);
            _timeProvider.Advance(TimeSpan.FromHours(1));
            await runner.RunCycleAsync(TestContext.Current.CancellationToken);
        }

        return errors;
    }

    private async Task ShouldBeParkedAsync(string jobName)
    {
        var row = await LoadAsync(jobName);
        row.NextRunOn.Should().Be(DateTime.MaxValue, "a schedule that cannot be stored is parked, never claimed");
        row.LastOutcome.Should().Be("Skipped");
        row.LastError.Should().Contain(jobName).And.Contain("128");
    }

    private Task<ScheduledJobEntry> LoadAsync(string jobName) =>
        _context.Set<ScheduledJobEntry>().AsNoTracking()
            .SingleAsync(e => e.JobName == jobName, TestContext.Current.CancellationToken);
}
