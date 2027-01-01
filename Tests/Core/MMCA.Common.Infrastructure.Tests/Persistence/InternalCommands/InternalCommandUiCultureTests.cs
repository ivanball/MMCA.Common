using System.Globalization;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands.Processing;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands;

/// <summary>
/// A deferred command runs in the language of the request that scheduled it (ADR-091): the password
/// reset and sign-in link mails are composed on the queue, and an account with no stored language must
/// get the one the visitor was using (ADC local test run 26, U-22). The request and the processor run
/// under different cultures here, as they do in a host.
/// </summary>
[Collection(nameof(InternalCommandProcessorTests))]
public sealed class InternalCommandUiCultureTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly InternalCommandTestHarness.InternalCommandTestContext _context;
    private readonly FakeTimeProvider _clock = new(InternalCommandTestHarness.Epoch);
    private readonly ExecutionLog _log = new();
    private readonly CultureInfo _original = CultureInfo.CurrentUICulture;
    private readonly List<string> _executedIn = [];

    public InternalCommandUiCultureTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = InternalCommandTestHarness.InternalCommandTestContext.Create(_connection);
        _log.OnExecuted = _ =>
        {
            _executedIn.Add(CultureInfo.CurrentUICulture.Name);
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _original;
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task ACommand_RunsInTheLanguageOfTheRequestThatScheduledIt()
    {
        await ScheduleInAsync("es", "spanish");
        await ScheduleInAsync("en-US", "english");

        await RunCycleInAsync("fr");

        _log.Executions.Select(e => e.Value).Should().BeEquivalentTo("spanish", "english");
        _executedIn.Should().BeEquivalentTo("es", "en-US");
    }

    [Fact]
    public async Task ACommandScheduledWithoutALanguage_RunsInTheProcessorsOwn()
    {
        // A background service in a container has the invariant culture, and a row written before the
        // column existed has no value: neither asked for a language.
        await ScheduleInAsync(string.Empty, "system");

        await RunCycleInAsync("fr");

        _executedIn.Should().Equal("fr");
        _context.ChangeTracker.Clear();
        var row = await _context.Set<InternalCommandMessage>().AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        row.UiCulture.Should().BeNull();
    }

    private async Task ScheduleInAsync(string culture, string value)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        var scheduler = InternalCommandTestHarness.CreateScheduler(
            _context, InternalCommandTestHarness.Settings(), _clock, Mock.Of<IInternalCommandSignal>());

        var result = await scheduler.ScheduleAsync(
            new RecordingCommand(value), cancellationToken: TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        _context.ChangeTracker.Clear();
    }

    private async Task RunCycleInAsync(string culture)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        var (processor, services) = InternalCommandTestHarness.CreateProcessor(
            _context,
            InternalCommandTestHarness.Settings(),
            _clock,
            collection => InternalCommandTestHarness.AddRecordingCommandPipeline(collection, _log));
        await using (services.ConfigureAwait(false))
        using (processor)
        {
            await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);
            CultureInfo.CurrentUICulture.Name.Should().Be(culture, "a row's language must not reach the next row or the loop");
        }
    }
}
